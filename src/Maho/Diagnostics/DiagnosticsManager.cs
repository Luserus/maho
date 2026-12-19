using System.Collections.Generic;
using System.Threading;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Diagnostics;

internal readonly record struct AmbiguityCandidate(
    string DisplayName,
    TextSpan? Span = null,
    SourceText? Source = null);

/// <summary>
/// Aggregates diagnostics produced during analysis and centralizes the message shapes used by
/// lexer and parser code. This keeps stage logic focused on detecting problems rather than on
/// formatting user-visible text.
/// </summary>
internal sealed partial class DiagnosticsManager
{
    private readonly List<Diagnostic> diagnostics = [];
    private readonly Lock gate = new();
    /// <summary>
    /// Default source associated with diagnostics reported through this manager. File-local lexer
    /// and parser runs set this once so fixed-message diagnostics do not have to thread the same
    /// <see cref="SourceText"/> through every report call.
    /// </summary>
    private readonly SourceText? defaultSource;

    /// <summary>
    /// Creates a diagnostics manager optionally pre-bound to one source buffer. Project-wide
    /// resolution can leave this unset and supply source identities only for diagnostics that need
    /// to be routed back to a particular file.
    /// </summary>
    public DiagnosticsManager(SourceText? defaultSource = null) => this.defaultSource = defaultSource;

    /// <summary>
    /// Gets diagnostics in report order so downstream projection can preserve stable ordering when
    /// two diagnostics share the same source location.
    /// </summary>
    public IReadOnlyList<Diagnostic> Diagnostics => diagnostics;

    /// <summary> Indicates whether any reported diagnostic should be treated as a failing analysis condition </summary>
    public bool HasErrors
    {
        get
        {
            lock (gate)
                return diagnostics.Exists(static diagnostic => diagnostic.Kind is DiagnosticKind.Error);
        }
    }

    /// <summary> Appends an already-constructed diagnostic to the shared collection. </summary>
    public void Report(Diagnostic diagnostic)
    {
        lock (gate)
            diagnostics.Add(diagnostic);
    }

    /// <summary> Gets the current number of reported diagnostics. </summary>
    public int Count
    {
        get
        {
            lock (gate)
                return diagnostics.Count;
        }
    }

    /// <summary> Removes previously reported diagnostics originating from <paramref name="source"/> within <paramref name="span"/>. </summary>
    public void RemoveInSpan(SourceText source, TextSpan span)
    {
        lock (gate)
        {
            diagnostics.RemoveAll(d =>
                ReferenceEquals(d.Source, source) &&
                d.Span.Start >= span.Start &&
                d.Span.End <= span.End);
        }
    }

    /// <summary>
    /// Deterministically sorts diagnostics added at or after <paramref name="startIndex"/> by source path,
    /// span, code, severity, and message so parallel resolution passes emit reproducible ordering.
    /// </summary>
    public void SortSince(int startIndex)
    {
        lock (gate)
        {
            int count = diagnostics.Count - startIndex;
            if (count > 1)
                diagnostics.Sort(startIndex, count, DeterministicComparer.Instance);
        }
    }

    private sealed class DeterministicComparer : IComparer<Diagnostic>
    {
        public static readonly DeterministicComparer Instance = new();

        public int Compare(Diagnostic? x, Diagnostic? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;

            int cmp = System.StringComparer.Ordinal.Compare(x.Source?.FilePath ?? string.Empty, y.Source?.FilePath ?? string.Empty);
            if (cmp != 0) return cmp;
            cmp = x.Span.Start.CompareTo(y.Span.Start);
            if (cmp != 0) return cmp;
            cmp = x.Span.End.CompareTo(y.Span.End);
            if (cmp != 0) return cmp;
            cmp = System.StringComparer.Ordinal.Compare(x.DiagnosticCode, y.DiagnosticCode);
            if (cmp != 0) return cmp;
            cmp = y.Kind.CompareTo(x.Kind); // Higher severity first on identical span/code
            if (cmp != 0) return cmp;
            return System.StringComparer.Ordinal.Compare(x.Message, y.Message);
        }
    }

    /// <summary> Reports an error diagnostic using the shared internal model. </summary>
    public void ReportError(string code, string message, TextSpan span, SourceText? source = null) =>
        Report(new Diagnostic(code, message, span, DiagnosticKind.Error, source: source ?? defaultSource));

    /// <summary> Creates a fluent <see cref="DiagnosticBuilder"/> for constructing a rich error diagnostic. </summary>
    public DiagnosticBuilder BuildError(string code, string message, TextSpan primarySpan, SourceText? source = null) =>
        new(this, code, message, DiagnosticKind.Error, primarySpan, source ?? defaultSource);

    /// <summary> Creates a fluent <see cref="DiagnosticBuilder"/> for constructing a rich warning diagnostic. </summary>
    public DiagnosticBuilder BuildWarning(string code, string message, TextSpan primarySpan, SourceText? source = null) =>
        new(this, code, message, DiagnosticKind.Warning, primarySpan, source ?? defaultSource);

    /// <summary> Creates a fluent <see cref="DiagnosticBuilder"/> for constructing a rich info diagnostic. </summary>
    public DiagnosticBuilder BuildInfo(string code, string message, TextSpan primarySpan, SourceText? source = null) =>
        new(this, code, message, DiagnosticKind.Info, primarySpan, source ?? defaultSource);

    /// <summary> Creates a fluent <see cref="DiagnosticBuilder"/> for constructing a subtle editor hint diagnostic. </summary>
    public DiagnosticBuilder BuildHint(string code, string message, TextSpan primarySpan, SourceText? source = null) =>
        new(this, code, message, DiagnosticKind.Hint, primarySpan, source ?? defaultSource);

    /// <summary> Helper to suppress cascading diagnostics when types contain error or unresolved markers. </summary>
    private static bool IsErrorOrUnresolved(params string?[] typeNames)
    {
        foreach (var name in typeNames)
        {
            if (name is not null && (name.Contains("<error>") || name.Contains("<unresolved>")))
                return true;
        }
        return false;
    }

    /// <summary> Reports that a referenced name does not exist in the current lexical scope. </summary>
    public void ReportNameNotFound(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH2017", $"the name '{name}' does not exist in the current context", span, source)
            .WithPrimaryLabel(span, $"'{name}' is not declared in this scope", source)
            .WithHelp("check for a missing declaration, typo, or import")
            .Report();

    /// <summary> Reports an unsupported binary operator or type mismatch between left and right operands,
    /// annotating the operator with a primary caret and the operands with secondary underlines.
    /// </summary>
    public void ReportTypeMismatch(
        TextSpan opSpan,
        string op,
        TextSpan lhsSpan,
        string lhsTypeName,
        TextSpan rhsSpan,
        string rhsTypeName,
        string? lhsLabel = null,
        string? rhsLabel = null,
        string? opName = null,
        string? note = null,
        string? help = null,
        SourceText? source = null)
    {
        if (IsErrorOrUnresolved(lhsTypeName, rhsTypeName))
            return;

        var lhsDisplay = lhsLabel ?? lhsTypeName;
        var rhsDisplay = rhsLabel ?? rhsTypeName;
        var builder = BuildError("MH2001", $"cannot apply binary operator '{op}' to types '{lhsTypeName}' and '{rhsTypeName}'", opSpan, source)
            .WithPrimaryLabel(opSpan, $"cannot apply '{op}'")
            .WithSecondaryLabel(lhsSpan, lhsDisplay)
            .WithSecondaryLabel(rhsSpan, rhsDisplay);

        if (note is not null)
            builder.WithNote(note);
        if (help is not null)
            builder.WithHelp(help);
        else if (!string.IsNullOrEmpty(opName))
            builder.WithHelp($"implement an operator trait marked with [OperatorFunction(\"{opName}\")] to support '{op}' for '{lhsTypeName}' and '{rhsTypeName}'");

        builder.Report();
    }

    /// <summary>
    /// Reports an unsupported unary operator on an operand.
    /// </summary>
    public void ReportUnaryTypeMismatch(
        TextSpan opSpan,
        string op,
        TextSpan operandSpan,
        string operandTypeName,
        string? operandLabel = null,
        string? opName = null,
        string? note = null,
        string? help = null,
        SourceText? source = null)
    {
        if (IsErrorOrUnresolved(operandTypeName))
            return;

        var operandDisplay = operandLabel ?? operandTypeName;
        var builder = BuildError("MH2002", $"cannot apply unary operator '{op}' to operand of type '{operandTypeName}'", opSpan, source)
            .WithPrimaryLabel(opSpan, $"cannot apply '{op}'")
            .WithSecondaryLabel(operandSpan, operandDisplay);

        if (note is not null)
            builder.WithNote(note);
        if (help is not null)
            builder.WithHelp(help);
        else if (!string.IsNullOrEmpty(opName))
            builder.WithHelp($"implement an operator trait marked with [OperatorFunction(\"{opName}\")] to support '{op}' for '{operandTypeName}'");

        builder.Report();
    }

    /// <summary> Reports an assignment type mismatch. </summary>
    public void ReportAssignmentTypeMismatch(
        TextSpan span,
        string rhsTypeName,
        string lhsTypeName,
        string? rhsLabel = null,
        string? lhsLabel = null,
        SourceText? source = null)
    {
        if (IsErrorOrUnresolved(rhsTypeName, lhsTypeName))
            return;

        var rhsDisplay = rhsLabel ?? rhsTypeName;
        BuildError("MH2003", $"cannot assign expression of type '{rhsTypeName}' to variable of type '{lhsTypeName}'", span, source)
            .WithPrimaryLabel(span, rhsDisplay, source)
            .Report();
    }

    /// <summary> Reports a function/method argument type mismatch. </summary>
    public void ReportArgumentTypeMismatch(
        TextSpan span,
        int index,
        string argTypeName,
        string paramTypeName,
        string? argLabel = null,
        string? paramLabel = null,
        SourceText? source = null)
    {
        if (IsErrorOrUnresolved(argTypeName, paramTypeName))
            return;

        var argDisplay = argLabel ?? argTypeName;
        BuildError("MH2004", $"argument {index}: cannot convert from '{argTypeName}' to '{paramTypeName}'", span, source)
            .WithPrimaryLabel(span, argDisplay, source)
            .Report();
    }

    /// <summary> Reports a call argument count mismatch. </summary>
    public void ReportArgumentCountMismatch(TextSpan span, int expected, int actual, SourceText? source = null) =>
        BuildError("MH2005", $"expected {expected} arguments, but received {actual}", span, source)
            .WithPrimaryLabel(span, $"expected {expected} arguments, but received {actual}", source)
            .Report();

    /// <summary> Reports a return type mismatch. </summary>
    public void ReportReturnTypeMismatch(
        TextSpan span,
        string exprTypeName,
        string returnTypeName,
        string? exprLabel = null,
        string? returnLabel = null,
        SourceText? source = null)
    {
        if (IsErrorOrUnresolved(exprTypeName, returnTypeName))
            return;

        var exprDisplay = exprLabel ?? exprTypeName;
        BuildError("MH2006", $"cannot convert return expression of type '{exprTypeName}' to return type '{returnTypeName}'", span, source)
            .WithPrimaryLabel(span, exprDisplay, source)
            .Report();
    }

    /// <summary> Reports a condition expression type mismatch. </summary>
    public void ReportConditionTypeMismatch(
        TextSpan span,
        string actualTypeName,
        string? actualLabel = null,
        SourceText? source = null)
    {
        if (IsErrorOrUnresolved(actualTypeName))
            return;

        var actualDisplay = actualLabel ?? actualTypeName;
        BuildError("MH2007", $"condition expression must have type 'Bool', but found '{actualTypeName}'", span, source)
            .WithPrimaryLabel(span, actualDisplay, source)
            .Report();
    }

    /// <summary> Reports an uninferrable variable type. </summary>
    public void ReportCannotInferType(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH2008", $"cannot infer type for variable '{name}' from initializer", span, source)
            .WithPrimaryLabel(span, $"variable '{name}' requires an explicit type or a typed initializer", source)
            .Report();

    /// <summary> Reports a use after an implicit move consumed a value. </summary>
    public void ReportUseAfterMove(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH1001", $"use of moved value '{name}'", span, source)
            .WithPrimaryLabel(span, $"'{name}' was moved and is no longer initialized", source)
            .WithHelp("assign a new value before using it, or use a Copy type")
            .Report();

    /// <summary> Reports a read, move, or borrow that is not definitely initialized on all paths. </summary>
    public void ReportUseOfPossiblyUninitializedValue(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH1002", $"use of possibly uninitialized value '{name}'", span, source)
            .WithPrimaryLabel(span, $"'{name}' is not initialized on every control-flow path", source)
            .Report();

    /// <summary> Reports an operation that conflicts with a live safe borrow. </summary>
    public void ReportBorrowConflict(
        TextSpan useSpan,
        string operation,
        string name,
        TextSpan borrowSpan,
        SourceText? useSource = null,
        SourceText? borrowSource = null) =>
        BuildError("MH1003", $"cannot {operation} '{name}' because it is borrowed", useSpan, useSource)
            .WithPrimaryLabel(useSpan, $"cannot {operation} while borrowed", useSource)
            .WithSecondaryLabel(borrowSpan, "borrowed here", borrowSource)
            .Report();

    /// <summary>Reports a safe borrow that would outlive the local storage it references.</summary>
    public void ReportBorrowEscapesLocal(
        TextSpan returnSpan,
        string name,
        TextSpan localSpan,
        SourceText? returnSource = null,
        SourceText? localSource = null) =>
        BuildError("MH1004", $"cannot return a reference to local value '{name}'", returnSpan, returnSource)
            .WithPrimaryLabel(returnSpan, "borrow escapes this function", returnSource)
            .WithSecondaryLabel(localSpan, $"'{name}' is local to this function", localSource)
            .WithHelp("return a borrow of a parameter or static/global storage instead")
            .Report();

    /// <summary>Reports an attempted implicit copy of a move-only referent through a safe alias/reference.</summary>
    public void ReportCannotCopyMoveOnlyAlias(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH1005", $"cannot copy move-only value '{name}' through a safe alias or reference", span, source)
            .WithPrimaryLabel(span, "this assignment requires Copy semantics", source)
            .WithHelp("use a Copy type, or redesign the API to transfer ownership from an owned value")
            .Report();

    /// <summary>Reports an attempted move of a field from a type implementing custom Move or Destructor.</summary>
    public void ReportPartialMoveDisallowed(TextSpan span, string fieldName, string typeName, SourceText? source = null) =>
        BuildError("MH1006", $"cannot move field '{fieldName}' out of type '{typeName}' because it implements explicit 'Move' or 'Destructor'", span, source)
            .WithPrimaryLabel(span, "partial move not permitted for types with custom lifecycle", source)
            .WithHelp("move the entire struct instead, or borrow the field by reference")
            .Report();

    /// <summary>Reports an attempted move of a struct that has partially moved fields.</summary>
    public void ReportCannotMovePartiallyMoved(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH1007", $"cannot move partially moved value '{name}'", span, source)
            .WithPrimaryLabel(span, $"'{name}' cannot be moved because one or more fields were moved out", source)
            .WithHelp("reassign all moved fields before moving the entire value")
            .Report();

    /// <summary>Reports a safe borrow of a temporary value that would escape its statement.</summary>
    public void ReportBorrowEscapesTemporary(TextSpan span, string targetDescription, SourceText? source = null) =>
        BuildError("MH1008", $"cannot borrow temporary value which does not outlive {targetDescription}", span, source)
            .WithPrimaryLabel(span, "temporary value does not live long enough", source)
            .WithHelp("bind the value to a named local variable before taking its reference")
            .Report();

    /// <summary>Reports a lifetime constraint or return-lifetime outlives mismatch.</summary>
    public void ReportLifetimeMismatch(
        TextSpan span,
        string message,
        string? help = null,
        TextSpan? secondarySpan = null,
        string? secondaryMessage = null,
        SourceText? source = null,
        SourceText? secondarySource = null)
    {
        var builder = BuildError("MH1009", message, span, source)
            .WithPrimaryLabel(span, message, source);

        if (secondarySpan is { } secSpan && secondaryMessage is not null)
            builder.WithSecondaryLabel(secSpan, secondaryMessage, secondarySource ?? source);

        if (help is not null)
            builder.WithHelp(help);

        builder.Report();
    }

    /// <summary>Reports an ambiguous return lifetime requiring an explicit annotation.</summary>
    public void ReportMissingElidedLifetime(TextSpan span, string functionName, SourceText? source = null) =>
        BuildError("MH1009", $"cannot infer return lifetime in function '{functionName}'", span, source)
            .WithPrimaryLabel(span, "expected explicit lifetime annotation on return reference or alias", source)
            .WithHelp("this function's signature contains multiple elided input borrow lifetimes; add an explicit lifetime parameter such as <'a>")
            .Report();

    /// <summary>Reports assignment to a non-lvalue expression.</summary>
    public void ReportCannotAssignToNonLValue(TextSpan span, SourceText? source = null) =>
        BuildError("MH2009", "the left-hand side of an assignment must be a variable, field, property or indexer", span, source)
            .WithPrimaryLabel(span, "invalid assignment target", source)
            .Report();

    /// <summary> Reports mutation or mutable borrow/call on an immutable variable, parameter, field, or reference. </summary>
    public void ReportCannotMutateImmutable(TextSpan span, string targetDescription, string reason, SourceText? source = null) =>
        BuildError("MH2038", $"cannot mutate immutable {targetDescription}: {reason}", span, source)
            .WithPrimaryLabel(span, reason, source)
            .WithHelp("declare the binding with 'mut' or accept 'this mut&'")
            .Report();

    /// <summary> Reports an assignment to an immutable variable, field, or reference after initialization. </summary>
    public void ReportCannotAssignToImmutable(TextSpan span, string targetDescription, string reason, SourceText? source = null) =>
        BuildError("MH2038", $"cannot assign to immutable {targetDescription} after initialization", span, source)
            .WithPrimaryLabel(span, reason, source)
            .WithHelp("declare the binding with 'mut' or accept 'this mut&'")
            .Report();

    /// <summary> Reports a tuple destructuring mismatch. </summary>
    public void ReportTupleDestructureMismatch(TextSpan span, string message, SourceText? source = null) =>
        BuildError("MH2010", $"tuple destructuring error: {message}", span, source)
            .WithPrimaryLabel(span, message, source)
            .Report();

    /// <summary>
    /// Reports a re-declared symbol in the same scope, pointing to both the re-declaration site
    /// (primary label) and the previous declaration site (secondary label).
    /// </summary>
    public void ReportDuplicateDeclaration(
        string symbolKind,
        string name,
        TextSpan redeclSpan,
        TextSpan firstDeclSpan,
        SourceText? redeclSource = null,
        SourceText? firstSource = null)
    {
        BuildError("MH0530", $"{symbolKind} '{name}' is already declared in this scope", redeclSpan, redeclSource)
            .WithPrimaryLabel(redeclSpan, $"'{name}' re-declared here", redeclSource)
            .WithSecondaryLabel(firstDeclSpan, $"previous declaration of '{name}' here", firstSource)
            .WithHelp($"consider renaming or removing one of the duplicate {symbolKind.ToLowerInvariant()} declarations")
            .Report();
    }

    /// <summary>
    /// Reports an error diagnostic that also preserves the expected syntax text for downstream
    /// renderers that want to produce more specific remediation hints.
    /// </summary>
    private void ReportExpected(
        string code,
        string expected,
        DiagnosticText found,
        TextSpan span,
        string? context = null,
        SourceText? source = null,
        TextSpan? unexpectedSpan = null)
    {
        var effectiveSource = source ?? defaultSource;
        IReadOnlyList<DiagnosticLabel> labels = [];
        TextSpan effectiveSpan = span;

        if (unexpectedSpan.HasValue)
        {
            if (effectiveSource is not null)
            {
                int expectedLine = effectiveSource.GetLineIndex(span.Start);
                int unexpectedLine = effectiveSource.GetLineIndex(unexpectedSpan.Value.Start);
                if (expectedLine != unexpectedLine)
                {
                    effectiveSpan = unexpectedSpan.Value;
                    labels =
                    [
                        new DiagnosticLabel(span, null, DiagnosticLabelStyle.Context, effectiveSource),
                        new DiagnosticLabel(unexpectedSpan.Value, null, DiagnosticLabelStyle.Primary, effectiveSource)
                    ];
                }
            }
            else
            {
                effectiveSpan = unexpectedSpan.Value;
                labels =
                [
                    new DiagnosticLabel(span, null, DiagnosticLabelStyle.Context, null),
                    new DiagnosticLabel(unexpectedSpan.Value, null, DiagnosticLabelStyle.Primary, null)
                ];
            }
        }

        Report(new Diagnostic(code, expected, found, effectiveSpan, DiagnosticKind.Error, context, effectiveSource)
        {
            Labels = labels
        });
    }

    /// <summary> Reports an invalid token emitted by the lexer, preserving the offending text when possible. </summary>
    public void ReportBadToken(TextSpan span, DiagnosticText tokenText) =>
        Report(new Diagnostic("MH0100", tokenText, span, DiagnosticKind.Error, source: defaultSource));

    /// <summary> Reports a string literal that could not be closed before the lexer had to recover. </summary>
    public void ReportUnterminatedString(TextSpan span, SourceText? source = null) =>
        ReportError("MH0101", "unterminated string literal", span, source);

    /// <summary> Reports a character literal that could not be closed before the lexer had to recover. </summary>
    public void ReportUnterminatedCharacter(TextSpan span, SourceText? source = null) =>
        ReportError("MH0102", "unterminated character literal", span, source);

    /// <summary> Reports a character literal whose delimiters contain no payload. </summary>
    public void ReportEmptyCharacterLiteral(TextSpan span, SourceText? source = null) =>
        ReportError("MH0103", "character literal cannot be empty", span, source);

    /// <summary> Reports a multi-line comment that was not closed before reaching the end of the source. </summary>
    public void ReportUnterminatedMultiLineComment(TextSpan span, SourceText? source = null) =>
        ReportError("MH0104", "unterminated multi-line comment", span, source);

    /// <summary> Reports an unrecognized or malformed escape sequence inside a string or character literal. </summary>
    public void ReportInvalidEscapeSequence(TextSpan span, string detail, SourceText? source = null) =>
        BuildError("MH0105", detail, span, source)
            .WithPrimaryLabel(span, "invalid escape sequence", source)
            .Report();

    /// <summary> Reports an out-of-range or surrogate Unicode escape inside a string or character literal. </summary>
    public void ReportInvalidUnicodeEscape(TextSpan span, string detail, SourceText? source = null) =>
        BuildError("MH0106", detail, span, source)
            .WithPrimaryLabel(span, "invalid Unicode scalar value", source)
            .Report();

    /// <summary> Reports a character literal (unsuffixed or suffixed) that does not decode to a single Unicode scalar value. </summary>
    public void ReportInvalidCharacterLiteralLength(TextSpan span, int scalarCount, SourceText? source = null) =>
        BuildError("MH0107", $"character literal must contain exactly one Unicode scalar value (found {scalarCount})", span, source)
            .WithPrimaryLabel(span, $"expected 1 Unicode scalar value, found {scalarCount}", source)
            .Report();

    /// <summary> Reports a parser recovery site where a specific token kind was required. </summary>
    public void ReportExpectedToken(TextSpan span, string expected, DiagnosticText found, string? context = null, SourceText? source = null, TextSpan? unexpectedSpan = null) =>
        ReportExpected("MH0120", expected, found, span, context, source, unexpectedSpan);

    /// <summary> Reports a parser recovery site where an expression was needed to continue meaningfully. </summary>
    public void ReportExpectedExpression(TextSpan span, DiagnosticText found, string? context = null, SourceText? source = null, TextSpan? unexpectedSpan = null) =>
        ReportExpected("MH0121", "an expression", found, span, context, source, unexpectedSpan);

    /// <summary> Reports a parser recovery site where an identifier-shaped token was required. </summary>
    public void ReportExpectedIdentifier(TextSpan span, DiagnosticText found, string? context = null, SourceText? source = null, TextSpan? unexpectedSpan = null) =>
        ReportExpected("MH0122", "an identifier", found, span, context, source, unexpectedSpan);

    /// <summary> Reports a parser recovery site where type syntax was required. </summary>
    public void ReportExpectedType(TextSpan span, DiagnosticText found, string? context = null, SourceText? source = null, TextSpan? unexpectedSpan = null) =>
        ReportExpected("MH0123", "a type", found, span, context, source, unexpectedSpan);

    /// <summary> Reports a parser recovery site where a declaration or type body was required. </summary>
    public void ReportExpectedBody(TextSpan span, string expected, DiagnosticText found, string? context = null, SourceText? source = null, TextSpan? unexpectedSpan = null) =>
        ReportExpected("MH0124", expected, found, span, context, source, unexpectedSpan);

    /// <summary> Reports that an alias variable was declared without an initializer. </summary>
    public void ReportAliasMustBeInitialized(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH0125", $"alias variable '{name}' must be initialized in its declaration", span, source)
            .WithPrimaryLabel(span, "alias declaration requires an initializer", source)
            .Report();

    /// <summary> Reports a parser recovery site where generic parameter syntax was required. </summary>
    public void ReportExpectedGenericParameter(TextSpan span, DiagnosticText found, string? context = null, SourceText? source = null, TextSpan? unexpectedSpan = null) =>
        ReportExpected("MH0126", "a generic parameter", found, span, context, source, unexpectedSpan);

    /// <summary> Reports a parser recovery site where pattern syntax was required. </summary>
    public void ReportExpectedPattern(TextSpan span, DiagnosticText found, string? context = null, SourceText? source = null, TextSpan? unexpectedSpan = null) =>
        ReportExpected("MH0127", "a pattern", found, span, context, source, unexpectedSpan);

    /// <summary> Reports that top-level statements require '#pragma toplevel enable'. </summary>
    public void ReportTopLevelPragmaRequired(TextSpan span, SourceText? source = null) =>
        BuildError("MH0160", "top-level statements require '#pragma toplevel enable' in this file", span, source)
            .WithPrimaryLabel(span, "top-level statements require '#pragma toplevel enable'", source)
            .WithHelp("add '#pragma toplevel enable' to the file or use an explicit main function")
            .Report();

    /// <summary> Reports that only one source file may contain top-level statements. </summary>
    public void ReportMultipleTopLevelSources(TextSpan span, SourceText? source = null) =>
        BuildError("MH0161", "only one source file may contain top-level statements", span, source)
            .WithPrimaryLabel(span, "extra top-level statement source declared here", source)
            .WithHelp("ensure only a single file in the project has top-level statements")
            .Report();

    /// <summary> Reports that 'Main' function can only be declared at top level in global or namespace scope. </summary>
    public void ReportMainMustBeTopLevel(TextSpan span, SourceText? source = null) =>
        BuildError("MH0162", "'Main' function can only be declared at top level in global or namespace scope", span, source)
            .WithPrimaryLabel(span, "'Main' cannot be declared as a type member", source)
            .WithHelp("move 'Main' to the top level of the file or namespace")
            .Report();

    /// <summary> Reports an invalid signature on the top-level 'Main' entry point. </summary>
    public void ReportInvalidMainSignature(TextSpan span, SourceText? source = null) =>
        BuildError("MH0163", "invalid 'Main' entry point signature; supported signatures are '() -> void', '() -> int32', '(Array<Str>) -> void', '(Array<Str>) -> int32', '(Str[&]) -> void', or '(Str[&]) -> int32'", span, source)
            .WithPrimaryLabel(span, "invalid 'Main' signature", source)
            .WithHelp("change the signature to a supported entry point signature, e.g. '() -> void' or '() -> int32'")
            .Report();

    /// <summary> Reports ambiguous 'Main' entry points across compilation units. </summary>
    public void ReportAmbiguousMainEntryPoint(TextSpan span, string message, SourceText? source = null) =>
        BuildError("MH0164", message, span, source)
            .WithPrimaryLabel(span, "ambiguous entry point", source)
            .WithHelp("specify the entry point file using the EntryFile configuration")
            .Report();

    /// <summary> Reports that a type declares more than one static constructor. </summary>
    public void ReportDuplicateStaticConstructor(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH0165", $"type '{typeName}' cannot declare more than one static constructor", span, source)
            .WithPrimaryLabel(span, "duplicate static constructor", source)
            .Report();

    /// <summary> Reports conflicting '#pragma managed' directives across compilation units. </summary>
    public void ReportConflictingManagedPragmas(TextSpan span, SourceText? source, TextSpan firstSpan, SourceText? firstSource) =>
        BuildError("MH0166", "conflicting '#pragma managed' directives across compilation units; '#pragma managed' applies to the entire compilation", span, source)
            .WithPrimaryLabel(span, "conflicting '#pragma managed' directive here", source)
            .WithSecondaryLabel(firstSpan, "previous '#pragma managed' directive defined here", firstSource)
            .WithHelp("ensure all files agree on '#pragma managed enable' or '#pragma managed disable', or configure 'AllowManaged' in the project file")
            .Report();

    /// <summary> Reports that an extension declares a stored field. </summary>
    public void ReportExtensionCannotDeclareFields(TextSpan span, SourceText? source = null) =>
        BuildError("MH0170", "extensions cannot declare stored fields", span, source)
            .WithPrimaryLabel(span, "extensions cannot declare stored fields", source)
            .Report();

    /// <summary> Reports that an extension specifies a base struct or class instead of an trait. </summary>
    public void ReportExtensionCannotSpecifyBaseStruct(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH0171", $"extensions cannot specify a base struct or class, only traits; found '{typeName}'", span, source)
            .WithPrimaryLabel(span, "base struct or class not permitted on extension", source)
            .Report();

    /// <summary> Reports that an extension method call is ambiguous between multiple extensions. </summary>
    public void ReportAmbiguousExtensionMethod(
        TextSpan span,
        string memberName,
        SourceText? source = null,
        IReadOnlyList<AmbiguityCandidate>? candidates = null)
    {
        string betweenText = FormatBetweenClause(candidates);
        string msg = betweenText.Length > 0
            ? $"call to extension method '{memberName}' is ambiguous {betweenText}"
            : $"call to extension method '{memberName}' is ambiguous between multiple extensions";
        var builder = BuildError("MH0172", msg, span, source)
            .WithPrimaryLabel(span, betweenText.Length > 0 ? $"ambiguous {betweenText}" : "ambiguous extension method call", source);
        AddCandidateLabels(builder, candidates);
        builder.Report();
    }

    /// <summary> Reports a generic parser mismatch when no narrower expectation is available. </summary>
    public void ReportUnexpectedToken(TextSpan span, DiagnosticText found, SourceText? source = null) =>
        ReportExpectedToken(span, "valid syntax", found, source: source);

    /// <summary>
    /// Reports a parser-synthesized missing token using a standardized found-text placeholder so
    /// renderers and tests can recognize recovery artifacts consistently.
    /// </summary>
    public void ReportMissingToken(TextSpan span, string expected, SourceText? source = null) =>
        ReportExpectedToken(span, expected, DiagnosticText.MissingToken, source: source);

    /// <summary>Reports an undeclared lifetime parameter name (e.g. <c>'missing</c>).</summary>
    public void ReportUnresolvedLifetime(TextSpan span, string lifetimeName, SourceText? source = null) =>
        BuildError("MH0500", $"use of undeclared lifetime name '{lifetimeName}'", span, source)
            .WithPrimaryLabel(span, $"lifetime '{lifetimeName}' is not declared in this scope", source)
            .WithHelp("declare the lifetime in the enclosing generic parameter list, or use 'static")
            .Report();

    /// <summary>
    /// Reports a type reference that could not be matched to any visible declaration.
    /// </summary>
    public void ReportUnresolvedTypeReference(
        TextSpan span,
        string typeName,
        SourceText? source = null,
        ExpansionOrigin? origin = null,
        string? arityNote = null)
    {
        var builder = BuildError("MH0500", $"could not resolve type '{typeName}'", span, source)
            .WithPrimaryLabel(span, $"type '{typeName}' not found", source)
            .WithExpansionOrigin(origin);

        if (arityNote is not null)
            builder.WithNote(arityNote);

        builder.WithHelp("check for a missing import or declaration")
            .Report();
    }

    /// <summary> Reports a type reference that matched more than one visible declaration. </summary>
    public void ReportAmbiguousTypeReference(
        TextSpan span,
        string typeName,
        SourceText? source = null,
        ExpansionOrigin? origin = null,
        IReadOnlyList<AmbiguityCandidate>? candidates = null)
    {
        string betweenText = FormatBetweenClause(candidates);
        string msg = betweenText.Length > 0
            ? $"type '{typeName}' is ambiguous in the current scope {betweenText}"
            : $"type '{typeName}' is ambiguous in the current scope";
        var builder = BuildError("MH0501", msg, span, source)
            .WithPrimaryLabel(span, betweenText.Length > 0 ? $"ambiguous reference to '{typeName}' ({betweenText})" : $"ambiguous reference to '{typeName}'", source)
            .WithExpansionOrigin(origin);
        AddCandidateLabels(builder, candidates);
        builder.WithHelp($"qualify '{typeName}' with its namespace or use an alias")
            .Report();
    }



    /// <summary> Reports a duplicate type declaration pointing to both declaration sites. </summary>
    public void ReportDuplicateTypeDeclaration(
        string typeName,
        TextSpan redeclSpan,
        TextSpan firstDeclSpan,
        SourceText? redeclSource = null,
        SourceText? firstSource = null) =>
        ReportDuplicateDeclaration("type", typeName, redeclSpan, firstDeclSpan, redeclSource, firstSource);

    /// <summary> Reports a duplicate alias declaration pointing to both declaration sites. </summary>
    public void ReportDuplicateAliasDeclaration(
        string aliasName,
        TextSpan redeclSpan,
        TextSpan firstDeclSpan,
        SourceText? redeclSource = null,
        SourceText? firstSource = null) =>
        ReportDuplicateDeclaration("alias", aliasName, redeclSpan, firstDeclSpan, redeclSource, firstSource);

    /// <summary> Reports that partial declarations of a type have conflicting type kinds. </summary>
    public void ReportConflictingPartialTypeKinds(
        string typeName,
        string firstKind,
        string redeclKind,
        TextSpan redeclSpan,
        TextSpan firstDeclSpan,
        SourceText? redeclSource = null,
        SourceText? firstSource = null)
    {
        BuildError(
            "MH0531",
            $"partial declarations of '{typeName}' have conflicting type kinds ('{firstKind}' and '{redeclKind}')",
            redeclSpan,
            redeclSource)
            .WithPrimaryLabel(redeclSpan, $"declared as '{redeclKind}' here", redeclSource)
            .WithSecondaryLabel(firstDeclSpan, $"declared as '{firstKind}' here", firstSource)
            .Report();
    }

    /// <summary> Reports a duplicate function declaration pointing to both declaration sites. </summary>
    public void ReportDuplicateFunctionDeclaration(
        string functionName,
        TextSpan redeclSpan,
        TextSpan firstDeclSpan,
        SourceText? redeclSource = null,
        SourceText? firstSource = null)
    {
        BuildError(
            "MH0532",
            $"function '{functionName}' with the same parameter types is already declared in this scope",
            redeclSpan,
            redeclSource)
            .WithPrimaryLabel(redeclSpan, $"'{functionName}' re-declared here", redeclSource)
            .WithSecondaryLabel(firstDeclSpan, $"previous declaration of '{functionName}' here", firstSource)
            .WithHelp("consider renaming the function or changing its parameter types")
            .Report();
    }

    /// <summary> Reports that a partial function has more than one defining declaration with a body. </summary>
    public void ReportMultiplePartialFunctionBodies(
        string functionName,
        TextSpan redeclSpan,
        TextSpan firstDeclSpan,
        SourceText? redeclSource = null,
        SourceText? firstSource = null)
    {
        BuildError(
            "MH0533",
            $"partial function '{functionName}' cannot have more than one defining declaration with a body",
            redeclSpan,
            redeclSource)
            .WithPrimaryLabel(redeclSpan, $"'{functionName}' already has an implementation here", redeclSource)
            .WithSecondaryLabel(firstDeclSpan, $"previous implementation of '{functionName}' here", firstSource)
            .WithHelp("remove the extra function body or merge the implementations")
            .Report();
    }

    /// <summary> Reports that declarations of a partial function have conflicting return types. </summary>
    public void ReportConflictingPartialFunctionReturnTypes(
        string functionName,
        TextSpan redeclSpan,
        TextSpan firstDeclSpan,
        SourceText? redeclSource = null,
        SourceText? firstSource = null)
    {
        BuildError(
            "MH0534",
            $"partial function declarations of '{functionName}' have conflicting return types",
            redeclSpan,
            redeclSource)
            .WithPrimaryLabel(redeclSpan, "conflicting return type declared here", redeclSource)
            .WithSecondaryLabel(firstDeclSpan, "previous return type declared here", firstSource)
            .Report();
    }

    /// <summary> Reports that a type participates in an inheritance cycle. </summary>
    public void ReportCyclicTypeHierarchy(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH0538", $"type '{typeName}' participates in a cycle in the type hierarchy", span, source)
            .WithPrimaryLabel(span, $"'{typeName}' participates in a cycle here", source)
            .WithHelp("break the inheritance cycle by removing one of the base types")
            .Report();

    /// <summary> Reports an inconsistent or cyclic inheritance order. </summary>
    public void ReportInconsistentInheritanceOrder(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH0539", $"inconsistent or cyclic inheritance order detected for type '{typeName}'", span, source)
            .WithPrimaryLabel(span, $"cannot compute a consistent C3 linearization for '{typeName}'", source)
            .WithHelp("reorder or simplify base types to resolve conflicting inheritance orders")
            .Report();

    /// <summary> Reports that a base constructor requires explicit initialization in the most-derived constructor. </summary>
    public void ReportBaseConstructorRequiresExplicitInit(TextSpan span, string baseName, SourceText? source = null) =>
        BuildError("MH0551", $"base '{baseName}' has no default constructor; derived type must explicitly initialize it", span, source)
            .WithPrimaryLabel(span, $"base '{baseName}' must be initialized here", source)
            .WithHelp($"add ':{baseName}(...)' to the constructor's base initializer list")
            .Report();

    /// <summary> Reports that a base initializer clause was placed on an ordinary (non-constructor) function. </summary>
    public void ReportInvalidBaseInitializerOnOrdinaryFunction(TextSpan span, SourceText? source = null) =>
        BuildError("MH0552", "base initializer clause can only be specified on a constructor function", span, source)
            .WithPrimaryLabel(span, "base initializer clause is not allowed on ordinary functions", source)
            .WithHelp("remove the ': Base(...)' clause or declare this function as a constructor 'func Ctor.Construct'")
            .Report();

    /// <summary> Reports that a base initializer specifies a type that is not an inherited base of the enclosing type. </summary>
    public void ReportTypeIsNotBaseOf(TextSpan span, string targetName, string typeName, SourceText? source = null) =>
        BuildError("MH0553", $"type '{targetName}' is not a base type of '{typeName}'", span, source)
            .WithPrimaryLabel(span, $"'{targetName}' is not inherited by '{typeName}'", source)
            .WithHelp($"remove '{targetName}' from the base initializer list or add it to the inheritance list of '{typeName}'")
            .Report();

    /// <summary> Reports that a base type is initialized more than once in a constructor base initializer list. </summary>
    public void ReportDuplicateBaseInitializer(TextSpan span, string baseName, SourceText? source = null) =>
        BuildError("MH0554", $"base '{baseName}' is already initialized in this base initializer list", span, source)
            .WithPrimaryLabel(span, $"duplicate initialization of base '{baseName}'", source)
            .WithHelp($"remove the redundant ':{baseName}(...)' initializer")
            .Report();

    /// <summary> Reports an attempt to take a thin reference to a non-contiguous / split base. </summary>
    public void ReportNonContiguousBaseConversion(TextSpan span, string baseName, SourceText? source = null) =>
        BuildError("MH0555", $"cannot convert derived reference to non-contiguous base '{baseName}'; use 'dyn {baseName}&' instead", span, source)
            .WithPrimaryLabel(span, $"sub-object '{baseName}' is non-contiguous in memory", source)
            .WithHelp($"convert to dynamic existential reference 'dyn {baseName}&' instead")
            .Report();

    /// <summary> Reports an ambiguous member access across sibling base types. </summary>
    public void ReportAmbiguousMemberAccess(
        TextSpan span,
        string memberName,
        string typeName,
        SourceText? source = null,
        IReadOnlyList<AmbiguityCandidate>? candidates = null)
    {
        string betweenText = FormatBetweenClause(candidates);
        string msg = betweenText.Length > 0
            ? $"ambiguous member '{memberName}' in type '{typeName}' {betweenText}; disambiguate by casting with 'as'"
            : $"ambiguous member '{memberName}' in type '{typeName}'; disambiguate by casting with 'as'";
        var builder = BuildError("MH0556", msg, span, source)
            .WithPrimaryLabel(span, betweenText.Length > 0 ? $"'{memberName}' is ambiguous {betweenText}" : $"'{memberName}' is declared in multiple base types", source);
        AddCandidateLabels(builder, candidates);
        builder.WithHelp($"disambiguate by casting the receiver: '(expr as Base).{memberName}'")
            .Report();
    }

    /// <summary> Reports that a concrete type does not implement a required abstract trait member. </summary>
    public void ReportUnimplementedTraitMember(
        TextSpan span,
        string typeName,
        string traitName,
        string memberName,
        SourceText? source = null,
        TextSpan? traitMemberSpan = null,
        SourceText? traitMemberSource = null,
        string? detail = null)
    {
        var msg = detail is null
            ? $"type '{typeName}' does not implement trait member '{traitName}.{memberName}'"
            : $"type '{typeName}' does not implement trait member '{traitName}.{memberName}': {detail}";

        var builder = BuildError("MH0550", msg, span, source)
            .WithPrimaryLabel(span, $"'{typeName}' does not implement trait member '{traitName}.{memberName}'", source);

        if (traitMemberSpan is { } memberSpan)
        {
            builder.WithSecondaryLabel(memberSpan, $"trait member '{traitName}.{memberName}' declared here", traitMemberSource);
        }

        builder.WithHelp($"implement '{traitName}.{memberName}' on '{typeName}' or provide a default implementation in '{traitName}'")
            .Report();
    }

    /// <summary> Reports an explicit trait method or property declared on a type or extension that does not implement that trait. </summary>
    public void ReportExplicitTraitNotImplemented(
        TextSpan span,
        string ownerName,
        string traitName,
        string memberName,
        string memberKind,
        SourceText? source = null)
    {
        BuildError(
            "MH0557",
            $"'{ownerName}' does not implement trait '{traitName}' for explicit {memberKind} '{traitName}.{memberName}'",
            span,
            source)
            .WithPrimaryLabel(span, $"'{traitName}' is not implemented by '{ownerName}'", source)
            .WithHelp($"implement '{traitName}' on '{ownerName}' or remove the '{traitName}.' qualifier")
            .Report();
    }

    /// <summary> Reports a duplicate variable declaration pointing to both declaration sites. </summary>
    public void ReportDuplicateVariableDeclaration(
        string variableName,
        TextSpan redeclSpan,
        TextSpan firstDeclSpan,
        SourceText? redeclSource = null,
        SourceText? firstSource = null)
    {
        BuildError(
            "MH0535",
            $"variable '{variableName}' is already declared in this scope",
            redeclSpan,
            redeclSource)
            .WithPrimaryLabel(redeclSpan, $"'{variableName}' re-declared here", redeclSource)
            .WithSecondaryLabel(firstDeclSpan, $"previous declaration of '{variableName}' here", firstSource)
            .WithHelp("consider renaming or removing one of the duplicate variable declarations")
            .Report();
    }

    /// <summary> Reports a duplicate property declaration pointing to both declaration sites. </summary>
    public void ReportDuplicatePropertyDeclaration(
        string propertyName,
        TextSpan redeclSpan,
        TextSpan firstDeclSpan,
        SourceText? redeclSource = null,
        SourceText? firstSource = null)
    {
        BuildError(
            "MH0536",
            $"property '{propertyName}' is already declared in this scope",
            redeclSpan,
            redeclSource)
            .WithPrimaryLabel(redeclSpan, $"'{propertyName}' re-declared here", redeclSource)
            .WithSecondaryLabel(firstDeclSpan, $"previous declaration of '{propertyName}' here", firstSource)
            .WithHelp("consider renaming or removing one of the duplicate property declarations")
            .Report();
    }

    /// <summary> Reports that a macro definition has an invalid syntax or missing arms. </summary>
    public void ReportInvalidMacroDeclaration(TextSpan span, string message, SourceText? source = null) =>
        BuildError("MH0200", message, span, source)
            .WithPrimaryLabel(span, message, source)
            .Report();

    /// <summary> Reports an invalid parameter pattern inside a macro arm. </summary>
    public void ReportInvalidMacroPattern(TextSpan span, string message, SourceText? source = null) =>
        BuildError("MH0201", message, span, source)
            .WithPrimaryLabel(span, message, source)
            .Report();

    /// <summary> Reports an invalid token concatenation in a macro template. </summary>
    public void ReportInvalidTokenConcatenation(TextSpan span, string message, SourceText? source = null) =>
        BuildError("MH0230", message, span, source)
            .WithPrimaryLabel(span, message, source)
            .Report();

    /// <summary> Reports that macro expansion exceeded the configured recursion depth limit. </summary>
    public void ReportMacroRecursionLimitExceeded(TextSpan span, string macroName, ulong limit, SourceText? source = null) =>
        BuildError("MH0600", $"recursion limit of {limit} exceeded while expanding macro '${macroName}'", span, source)
            .WithPrimaryLabel(span, $"recursion limit reached during expansion of '${macroName}'", source)
            .WithHelp($"consider simplifying the macro or increasing 'MacroRecursionLimit' (current: {limit})")
            .Report();

    /// <summary> Reports that arguments supplied to a macro invocation matched none of the macro's arms. </summary>
    public void ReportNoMatchingMacroArm(TextSpan span, string macroName, SourceText? source = null) =>
        BuildError("MH0601", $"no matching arm found for macro '${macroName}' with the supplied arguments", span, source)
            .WithPrimaryLabel(span, $"no arm of '${macroName}' matched these arguments", source)
            .Report();

    /// <summary> Reports a macro invocation whose macro symbol could not be found in scope. </summary>
    public void ReportUnresolvedMacro(TextSpan span, string macroName, SourceText? source = null) =>
        BuildError("MH0602", $"could not resolve macro '${macroName}'", span, source)
            .WithPrimaryLabel(span, $"macro '${macroName}' not found", source)
            .WithHelp("check for a missing import or macro declaration")
            .Report();

    /// <summary> Reports a macro invocation targeting a macro that is inaccessible due to visibility rules. </summary>
    public void ReportInaccessibleMacro(TextSpan span, string macroName, SourceText? source = null) =>
        BuildError("MH0605", $"macro '${macroName}' is inaccessible due to its protection level", span, source)
            .WithPrimaryLabel(span, $"macro '${macroName}' is not accessible here", source)
            .WithHelp("mark the macro 'public' or invoke it from a scope with access")
            .Report();

    /// <summary> Reports a macro invocation used in an incompatible context (e.g. statement macro in expression). </summary>
    public void ReportInvalidMacroContext(TextSpan span, string macroName, string expectedContext, string actualContent, SourceText? source = null) =>
        BuildError("MH0603", $"macro '${macroName}' produces {actualContent} and cannot be used in {expectedContext} context", span, source)
            .WithPrimaryLabel(span, $"cannot use {actualContent} macro in {expectedContext} context", source)
            .Report();

    /// <summary> Reports a mutual dependency cycle or deadlock during macro expansion. </summary>
    public void ReportMacroDependencyCycle(TextSpan span, string macroName, SourceText? source = null) =>
        BuildError("MH0604", $"macro '${macroName}' participates in a circular dependency or expansion deadlock", span, source)
            .WithPrimaryLabel(span, $"circular macro expansion involves '${macroName}' here", source)
            .Report();

    /// <summary> Reports an explicit compile-time error emitted by <c>$CompileError</c>. </summary>
    public void ReportMacroCompileError(TextSpan span, string message, SourceText? source = null) =>
        BuildError("MH0606", message, span, source)
            .WithPrimaryLabel(span, message, source)
            .Report();

    /// <summary> Reports an explicit compile-time warning emitted by <c>$CompileWarning</c>. </summary>
    public void ReportMacroCompileWarning(TextSpan span, string message, SourceText? source = null) =>
        BuildWarning("MH0607", message, span, source)
            .WithPrimaryLabel(span, message, source)
            .Report();

    /// <summary> Reports an attribute macro application targeting a declarative <c>macro</c> instead of <c>procmacro attribute</c>. </summary>
    public void ReportAttributeMacroRequiresProcMacro(TextSpan span, string macroName, SourceText? source = null) =>
        BuildError("MH0608", $"attribute macro '[${macroName}]' must be declared as 'procmacro attribute ${macroName}(...)' rather than declarative 'macro'", span, source)
            .WithPrimaryLabel(span, $"expected 'procmacro attribute ${macroName}'", source)
            .Report();

    /// <summary> Reports an invalid argument or missing trait list passed to <c>[$Derive(...)]</c>. </summary>
    public void ReportInvalidDeriveMacroArgument(TextSpan span, string message, SourceText? source = null) =>
        BuildError("MH0612", $"invalid '[$Derive]' argument: {message}", span, source)
            .WithPrimaryLabel(span, message, source)
            .Report();

    /// <summary> Reports an unknown intrinsic attribute name declared with the intrinsic modifier. </summary>
    public void ReportUnknownIntrinsicAttribute(TextSpan span, string attributeName, SourceText? source = null) =>
        BuildError("MH0540", $"unknown intrinsic attribute '{attributeName}'", span, source)
            .WithPrimaryLabel(span, $"'{attributeName}' is not a recognized compiler intrinsic attribute", source)
            .WithHelp("only compiler-known intrinsic attributes (such as 'IntrinsicType') can be declared with the 'intrinsic' modifier")
            .Report();

    /// <summary> Reports an invalid signature for an intrinsic attribute declaration. </summary>
    public void ReportInvalidIntrinsicAttributeSignature(TextSpan span, string message, SourceText? source = null, string attributeName = "IntrinsicType") =>
        BuildError("MH0541", $"invalid signature for intrinsic attribute '{attributeName}': {message}", span, source)
            .WithPrimaryLabel(span, message, source)
            .Report();

    /// <summary> Reports an invalid signature for an operator function declaration. </summary>
    public void ReportInvalidOperatorFunctionSignature(TextSpan span, string operatorName, string reason, SourceText? source = null) =>
        BuildError("MH0560", $"invalid signature for operator function '{operatorName}': {reason}", span, source)
            .WithPrimaryLabel(span, reason, source)
            .Report();

    /// <summary> Reports a duplicate operator function declaration. </summary>
    public void ReportDuplicateOperatorFunction(
        string operatorName,
        TextSpan redeclSpan,
        TextSpan? firstDeclSpan = null,
        SourceText? redeclSource = null,
        SourceText? firstSource = null)
    {
        var builder = BuildError("MH0563", $"duplicate operator function declaration for operator '{operatorName}'; only one trait operator function is allowed per operator", redeclSpan, redeclSource)
            .WithPrimaryLabel(redeclSpan, $"duplicate declaration of operator function '{operatorName}' here", redeclSource);

        if (firstDeclSpan is { } firstSpan)
            builder.WithSecondaryLabel(firstSpan, $"previous declaration of operator function '{operatorName}' here", firstSource);

        builder.WithHelp($"only one trait can declare an [OperatorFunction(\"{operatorName}\")] contract")
            .Report();
    }


    /// <summary> Formats a human-readable clause listing distinct ambiguity candidate names. </summary>
    private static string FormatBetweenClause(IReadOnlyList<AmbiguityCandidate>? candidates)
    {
        if (candidates is null || candidates.Count == 0)
            return string.Empty;

        var uniqueNames = new List<string>(candidates.Count);
        foreach (var c in candidates)
        {
            if (!uniqueNames.Contains(c.DisplayName))
                uniqueNames.Add(c.DisplayName);
        }

        if (uniqueNames.Count == 1)
            return $"between multiple declarations of '{uniqueNames[0]}'";

        if (uniqueNames.Count == 2)
            return $"between '{uniqueNames[0]}' and '{uniqueNames[1]}'";

        var allButLast = string.Join("', '", uniqueNames.GetRange(0, uniqueNames.Count - 1));
        return $"between '{allButLast}', and '{uniqueNames[^1]}'";
    }

    /// <summary> Attaches secondary diagnostic labels for each ambiguity candidate with a non-empty span. </summary>
    private static void AddCandidateLabels(DiagnosticBuilder builder, IReadOnlyList<AmbiguityCandidate>? candidates)
    {
        if (candidates is null)
            return;

        foreach (var candidate in candidates)
        {
            if (candidate.Span is { } cSpan && cSpan.Length > 0)
                builder.WithSecondaryLabel(cSpan, $"candidate '{candidate.DisplayName}' here", candidate.Source);
        }
    }
}
