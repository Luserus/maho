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
internal sealed class DiagnosticsManager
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
            builder.WithHelp($"implement an operator interface marked with [OperatorFunction(\"{opName}\")] to support '{op}' for '{lhsTypeName}' and '{rhsTypeName}'");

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
            builder.WithHelp($"implement an operator interface marked with [OperatorFunction(\"{opName}\")] to support '{op}' for '{operandTypeName}'");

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

    /// <summary> Reports that an extension declares a stored field. </summary>
    public void ReportExtensionCannotDeclareFields(TextSpan span, SourceText? source = null) =>
        BuildError("MH0170", "extensions cannot declare stored fields", span, source)
            .WithPrimaryLabel(span, "extensions cannot declare stored fields", source)
            .Report();

    /// <summary> Reports that an extension specifies a base struct or class instead of an interface. </summary>
    public void ReportExtensionCannotSpecifyBaseStruct(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH0171", $"extensions cannot specify a base struct or class, only interfaces; found '{typeName}'", span, source)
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

    /// <summary> Reports that a concrete type does not implement a required abstract interface member. </summary>
    public void ReportUnimplementedInterfaceMember(
        TextSpan span,
        string typeName,
        string interfaceName,
        string memberName,
        SourceText? source = null,
        TextSpan? interfaceMemberSpan = null,
        SourceText? interfaceMemberSource = null,
        string? detail = null)
    {
        var msg = detail is null
            ? $"type '{typeName}' does not implement interface member '{interfaceName}.{memberName}'"
            : $"type '{typeName}' does not implement interface member '{interfaceName}.{memberName}': {detail}";

        var builder = BuildError("MH0550", msg, span, source)
            .WithPrimaryLabel(span, $"'{typeName}' does not implement interface member '{interfaceName}.{memberName}'", source);

        if (interfaceMemberSpan is { } memberSpan)
        {
            builder.WithSecondaryLabel(memberSpan, $"interface member '{interfaceName}.{memberName}' declared here", interfaceMemberSource);
        }

        builder.WithHelp($"implement '{interfaceName}.{memberName}' on '{typeName}' or provide a default implementation in '{interfaceName}'")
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
        var builder = BuildError("MH0563", $"duplicate operator function declaration for operator '{operatorName}'; only one interface operator function is allowed per operator", redeclSpan, redeclSource)
            .WithPrimaryLabel(redeclSpan, $"duplicate declaration of operator function '{operatorName}' here", redeclSource);

        if (firstDeclSpan is { } firstSpan)
            builder.WithSecondaryLabel(firstSpan, $"previous declaration of operator function '{operatorName}' here", firstSource);

        builder.WithHelp($"only one interface can declare an [OperatorFunction(\"{operatorName}\")] contract")
            .Report();
    }

    /// <summary> Reports a method overload that differs solely by receiver modifier. </summary>
    public void ReportMethodOverloadSolelyByReceiver(
        string methodName,
        TextSpan redeclSpan,
        TextSpan? firstDeclSpan = null,
        SourceText? redeclSource = null,
        SourceText? firstSource = null)
    {
        var builder = BuildError(
            "MH0564",
            $"method '{methodName}' cannot be overloaded solely by receiver modifier; use distinct method names or generic parameters",
            redeclSpan,
            redeclSource)
            .WithPrimaryLabel(redeclSpan, "conflicting receiver overload", redeclSource);

        if (firstDeclSpan.HasValue)
            builder = builder.WithSecondaryLabel(firstDeclSpan.Value, "previous receiver declaration here", firstSource);

        builder.Report();
    }

    /// <summary> Reports a default generic type that does not satisfy declared type constraints. </summary>
    public void ReportDefaultGenericConstraintViolation(
        TextSpan span,
        string paramName,
        string defaultTypeName,
        string constraintName,
        SourceText? source = null) =>
        BuildError("MH0125", $"default type '{defaultTypeName}' for generic parameter '{paramName}' does not satisfy constraint '{constraintName}'", span, source)
            .WithPrimaryLabel(span, $"does not satisfy '{constraintName}'", source)
            .Report();

    /// <summary> Reports an unknown intrinsic type literal applied via IntrinsicType. </summary>
    public void ReportUnknownIntrinsicType(TextSpan span, string intrinsicLiteral, SourceText? source = null) =>
        BuildError("MH0542", $"unknown intrinsic type '{intrinsicLiteral}'", span, source)
            .WithPrimaryLabel(span, $"'{intrinsicLiteral}' is not a recognized compiler intrinsic type", source)
            .Report();

    /// <summary> Reports a duplicate intrinsic type declaration. </summary>
    public void ReportDuplicateIntrinsicType(
        string intrinsicName,
        TextSpan redeclSpan,
        TextSpan? firstDeclSpan = null,
        SourceText? redeclSource = null,
        SourceText? firstSource = null)
    {
        var builder = BuildError("MH0543", $"intrinsic type '{intrinsicName}' is already declared", redeclSpan, redeclSource)
            .WithPrimaryLabel(redeclSpan, $"duplicate declaration of intrinsic '{intrinsicName}' here", redeclSource);

        if (firstDeclSpan is { } firstSpan)
            builder.WithSecondaryLabel(firstSpan, $"previous declaration of intrinsic '{intrinsicName}' here", firstSource);

        builder.WithHelp($"intrinsic types can only be declared once across the project and its referenced libraries")
            .Report();
    }

    /// <summary> Reports that an intrinsic type does not satisfy its required ABI contract. </summary>
    public void ReportIntrinsicAbiMismatch(TextSpan span, string typeName, string intrinsicName, string reason, SourceText? source = null) =>
        BuildError("MH0020", $"type '{typeName}' does not satisfy the ABI contract for intrinsic '{intrinsicName}': {reason}", span, source)
            .WithPrimaryLabel(span, reason, source)
            .Report();

    /// <summary> Reports that syntax requires an intrinsic type that was not declared or failed verification. </summary>
    public void ReportMissingIntrinsicForSyntax(TextSpan span, string syntaxDescription, string requiredIntrinsic, SourceText? source = null) =>
        BuildError("MH0021", $"{syntaxDescription} requires intrinsic type '{requiredIntrinsic}' to be declared", span, source)
            .WithPrimaryLabel(span, $"requires intrinsic '{requiredIntrinsic}'", source)
            .WithHelp($"declare a type with [IntrinsicType(\"{requiredIntrinsic}\")] or reference a library that defines it")
            .Report();

    /// <summary> Reports a non-exhaustive pattern match. </summary>
    public void ReportNonExhaustiveMatch(TextSpan span, string missingVariant, SourceText? source = null) =>
        BuildError("MH0605", $"match expression is not exhaustive; missing variant '{missingVariant}'", span, source)
            .WithPrimaryLabel(span, $"missing pattern arm for variant '{missingVariant}'", source)
            .WithHelp("add the missing variant arm or a wildcard pattern '_' to make the match exhaustive")
            .Report();

    /// <summary> Reports that a type implements both Destructor and Copy. </summary>
    public void ReportDestructorNandCopy(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH0561", $"type '{typeName}' cannot implement both 'Destructor' and 'Copy'; types with destructors must use move semantics", span, source)
            .WithPrimaryLabel(span, "cannot implement both 'Destructor' and 'Copy'", source)
            .Report();

    /// <summary> Reports that a type implements both Copy and Move. </summary>
    public void ReportCopyNandMove(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH0562", $"type '{typeName}' cannot implement both 'Copy' and 'Move'; a type must be exclusively Copy or exclusively Move", span, source)
            .WithPrimaryLabel(span, "cannot implement both 'Copy' and 'Move'", source)
            .Report();

    /// <summary> Reports incompatible branch types in conditional expression. </summary>
    public void ReportAmbiguousConditionalBranches(
        TextSpan span,
        string thenType,
        string elseType,
        string? thenLabel = null,
        string? elseLabel = null,
        SourceText? source = null)
    {
        if (IsErrorOrUnresolved(thenType, elseType))
            return;

        var thenDisplay = thenLabel ?? thenType;
        var elseDisplay = elseLabel ?? elseType;
        BuildError("MH2011", $"conditional branches evaluate to different types '{thenType}' and '{elseType}'; explicit cast to a common base type is required", span, source)
            .WithPrimaryLabel(span, $"branches evaluate to '{thenDisplay}' and '{elseDisplay}'", source)
            .WithHelp("cast branches explicitly to a common base type or interface")
            .Report();
    }

    /// <summary> Reports conflicting return types in inferred function. </summary>
    public void ReportConflictingReturnType(TextSpan span, string actualType, string previousType, SourceText? source = null)
    {
        if (IsErrorOrUnresolved(actualType, previousType))
            return;

        BuildError("MH2012", $"return statement returns type '{actualType}', which conflicts with previous return type '{previousType}'; all return branches must return the exact same type or require explicit return type declaration", span, source)
            .WithPrimaryLabel(span, $"returns '{actualType}' but previous return yielded '{previousType}'", source)
            .Report();
    }

    /// <summary> Reports ambiguous literal conversion when multiple literal overloads exist. </summary>
    public void ReportAmbiguousLiteralConversion(
        TextSpan span,
        string typeName,
        string overloads,
        string? labelTypeName = null,
        SourceText? source = null)
    {
        var labelType = labelTypeName ?? typeName;
        BuildError("MH2013", $"ambiguous literal conversion for type '{typeName}'; multiple literal overloads exist ({overloads}); explicit suffix required", span, source)
            .WithPrimaryLabel(span, $"ambiguous literal overloads: {overloads}", source)
            .WithHelp("provide an explicit literal suffix to select the intended overload")
            .Report();
    }

    /// <summary> Reports that a member was not found on a type. </summary>
    public void ReportMemberNotFound(
        TextSpan span,
        string memberName,
        string typeName,
        string? labelTypeName = null,
        SourceText? source = null)
    {
        if (IsErrorOrUnresolved(typeName))
            return;

        var labelType = labelTypeName ?? typeName;
        BuildError("MH2014", $"type '{typeName}' does not contain a definition for '{memberName}'", span, source)
            .WithPrimaryLabel(span, $"'{memberName}' not found on '{labelType}'", source)
            .Report();
    }

    /// <summary> Reports that an expression is not callable or has no matching Call operator overload. </summary>
    public void ReportTypeNotCallable(
        TextSpan span,
        string typeName,
        string? labelTypeName = null,
        SourceText? source = null)
    {
        if (IsErrorOrUnresolved(typeName))
            return;

        var labelType = labelTypeName ?? typeName;
        BuildError("MH0611", $"type '{typeName}' is not callable or has no matching overload for 'Call'", span, source)
            .WithPrimaryLabel(span, $"'{labelType}' is not callable", source)
            .WithHelp($"implement 'Callable<TReturn, ...>' to make instances of '{typeName}' invocable")
            .Report();
    }

    /// <summary> Reports an attempt to match on an untagged sum type without discriminant. </summary>
    public void ReportUntaggedMatchDisallowed(TextSpan span, string sumTypeName, SourceText? source = null) =>
        BuildError("MH0606", $"cannot match on untagged sum type '{sumTypeName}' without discriminant", span, source)
            .WithPrimaryLabel(span, $"cannot match on '{sumTypeName}' because it is untagged", source)
            .WithHelp("untagged sum types have no runtime discriminant; access them via untagged methods")
            .Report();

    /// <summary> Reports an invalid pattern that does not match any variant or constituent of the sum type. </summary>
    public void ReportInvalidPatternForSumType(TextSpan span, string patternName, string sumTypeName, SourceText? source = null) =>
        BuildError("MH0607", $"pattern '{patternName}' is not a valid variant or constituent of sum type '{sumTypeName}'", span, source)
            .WithPrimaryLabel(span, $"'{patternName}' does not belong to sum type '{sumTypeName}'", source)
            .Report();

    /// <summary> Reports invocation of an ordinary method on an untagged sum type receiver. </summary>
    public void ReportUntaggedMethodMismatch(TextSpan span, string methodName, string sumTypeName, SourceText? source = null) =>
        BuildError("MH0608", $"cannot invoke ordinary instance method '{methodName}' on untagged sum type '{sumTypeName}'", span, source)
            .WithPrimaryLabel(span, $"cannot invoke non-untagged method '{methodName}' on untagged receiver", source)
            .WithHelp("untagged sum type instances can only invoke methods declared with the 'untagged' modifier")
            .Report();

    /// <summary> Reports a direct invocation of a variant-level method on a sum type instance. </summary>
    public void ReportDirectVariantMethodInvocation(TextSpan span, string methodName, string sumTypeName, SourceText? source = null) =>
        BuildError("MH0609", $"'{methodName}' is a variant of sum type '{sumTypeName}'; invoke methods via pattern matching", span, source)
            .WithPrimaryLabel(span, $"cannot call variant method '{methodName}' directly on sum type '{sumTypeName}'", source)
            .WithHelp("match on the sum type instance to unwrap the variant before invoking variant methods")
            .Report();

    /// <summary> Reports usage of an untagged-defined type without the untagged modifier. </summary>
    public void ReportUntaggedDefinitionTaggedUsage(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH0610", $"'untagged' type '{typeName}' must be declared with 'untagged' modifier", span, source)
            .WithPrimaryLabel(span, $"'{typeName}' was defined as untagged and must be declared as 'untagged {typeName}'", source)
            .Report();

    /// <summary> Reports an uninferrable lambda parameter type. </summary>
    public void ReportCannotInferLambdaParameterType(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH2015", $"cannot infer type for lambda parameter '{name}'; an explicit type annotation is required", span, source)
            .WithPrimaryLabel(span, $"lambda parameter '{name}' requires an explicit type", source)
            .WithHelp("specify the parameter type explicitly (e.g. (int x) => ...)")
            .Report();

    /// <summary> Reports a trailing expression in a lambda block body. </summary>
    public void ReportLambdaBlockBodyTrailingExpression(TextSpan span, SourceText? source = null) =>
        BuildError("MH2016", "lambda block body must end with an explicit return statement; trailing expressions are not permitted", span, source)
            .WithPrimaryLabel(span, "trailing expression not permitted in lambda block body", source)
            .WithHelp("add an explicit 'return' statement")
            .Report();

    /// <summary> Reports that not all reachable code paths return a value in a non-Unit function. </summary>
    public void ReportMissingReturn(TextSpan span, string functionName, SourceText? source = null) =>
        BuildError("MH1010", $"not all code paths return a value in function '{functionName}'", span, source)
            .WithPrimaryLabel(span, $"missing return statement on at least one reachable code path in '{functionName}'", source)
            .WithHelp("ensure all reachable code paths end with a 'return' statement or return type 'Never'")
            .Report();

    /// <summary> Reports that all code paths in a function diverge, so it must be declared with return type 'Never'. </summary>
    public void ReportFunctionMustReturnNever(TextSpan span, string functionName, string declaredReturnType, SourceText? source = null) =>
        BuildError("MH1011", $"function '{functionName}' never returns and must be declared with return type 'Never'", span, source)
            .WithPrimaryLabel(span, $"function declared with return type '{declaredReturnType}', but never returns", source)
            .WithHelp($"all execution paths diverge; declare the return type as 'Never' (e.g. func {functionName}(...) -> Never)")
            .Report();

    /// <summary> Reports an attempt to access an instance member on a type without an instance reference. </summary>
    public void ReportCannotAccessInstanceMemberOnType(TextSpan span, string memberName, string typeName, SourceText? source = null) =>
        BuildError("MH2019", $"an object reference is required for the non-static field, method, or property '{memberName}' on type '{typeName}'", span, source)
            .WithPrimaryLabel(span, $"non-static member '{memberName}' cannot be accessed through type '{typeName}'", source)
            .WithHelp("create or provide an instance of the type to access this member")
            .Report();

    /// <summary> Reports an attempt to access a static member through an instance reference. </summary>
    public void ReportCannotAccessStaticMemberOnInstance(TextSpan span, string memberName, string typeName, SourceText? source = null) =>
        BuildError("MH2020", $"static member '{memberName}' cannot be accessed with an instance reference on type '{typeName}'", span, source)
            .WithPrimaryLabel(span, $"static member '{memberName}' cannot be accessed via instance", source)
            .WithHelp($"qualify it with the type name instead: '{typeName}.{memberName}'")
            .Report();

    /// <summary> Reports an invalid modifier for a declaration kind. </summary>
    public void ReportInvalidModifier(TextSpan span, string modifier, string itemKind, string name, SourceText? source = null) =>
        BuildError("MH0128", $"modifier '{modifier}' is not valid for {itemKind} declaration '{name}'", span, source)
            .WithPrimaryLabel(span, $"modifier '{modifier}' not allowed on {itemKind}", source)
            .Report();

    /// <summary> Reports that a global variable declaration is missing the required static modifier. </summary>
    public void ReportGlobalMissingStatic(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH0128", $"global variable '{name}' must be declared with 'static' modifier", span, source)
            .WithPrimaryLabel(span, "missing 'static' modifier", source)
            .WithHelp("add the 'static' modifier: e.g. 'static ...'")
            .Report();

    /// <summary> Reports that a modifier is out of canonical order. </summary>
    public void ReportModifierOutOfOrder(TextSpan span, string modifier, string name, string canonicalOrder, SourceText? source = null) =>
        BuildError("MH0129", $"modifier '{modifier}' is out of order on declaration '{name}'; expected order: {canonicalOrder}", span, source)
            .WithPrimaryLabel(span, $"out of order modifier '{modifier}'", source)
            .WithHelp($"reorder modifiers to follow canonical order: {canonicalOrder}")
            .Report();

    /// <summary> Reports a duplicate modifier on a declaration. </summary>
    public void ReportDuplicateModifier(TextSpan span, string modifier, string name, SourceText? source = null) =>
        BuildError("MH0130", $"duplicate modifier '{modifier}' on declaration '{name}'", span, source)
            .WithPrimaryLabel(span, $"duplicate modifier '{modifier}'", source)
            .Report();

    /// <summary> Reports conflicting modifiers on a declaration. </summary>
    public void ReportConflictingModifiers(TextSpan span, string modifier1, string modifier2, string name, SourceText? source = null) =>
        BuildError("MH0131", $"conflicting modifiers '{modifier1}' and '{modifier2}' on declaration '{name}'", span, source)
            .WithPrimaryLabel(span, $"cannot combine '{modifier1}' with '{modifier2}'", source)
            .Report();

    /// <summary> Reports an attempt to access a private member from outside its declaring type. </summary>
    public void ReportCannotAccessPrivateMember(TextSpan span, string memberName, string declaringTypeName, SourceText? source = null) =>
        BuildError("MH0520", $"cannot access private member '{memberName}' of type '{declaringTypeName}'", span, source)
            .WithPrimaryLabel(span, $"'{memberName}' is private to '{declaringTypeName}'", source)
            .Report();

    /// <summary> Reports an attempt to access a protected member from an unrelated type. </summary>
    public void ReportCannotAccessProtectedMember(TextSpan span, string memberName, string declaringTypeName, string currentTypeName, SourceText? source = null) =>
        BuildError("MH0521", $"cannot access protected member '{memberName}' of type '{declaringTypeName}' from type '{currentTypeName}'", span, source)
            .WithPrimaryLabel(span, $"'{memberName}' is protected in '{declaringTypeName}'", source)
            .WithHelp($"type '{currentTypeName}' must inherit from '{declaringTypeName}' to access protected member '{memberName}'")
            .Report();

    /// <summary> Reports an attempt to access an internal member from an external project. </summary>
    public void ReportCannotAccessInternalMember(TextSpan span, string memberName, string declaringTypeName, SourceText? source = null) =>
        BuildError("MH0522", $"cannot access internal member '{memberName}' of type '{declaringTypeName}' from external project", span, source)
            .WithPrimaryLabel(span, $"'{memberName}' is internal to its project", source)
            .Report();

    /// <summary> Reports an attempt to access a type that is not accessible due to its protection level. </summary>
    public void ReportCannotAccessInaccessibleType(TextSpan span, string typeName, string accessibility, SourceText? source = null) =>
        BuildError("MH0523", $"cannot access {accessibility} type '{typeName}' due to its protection level", span, source)
            .WithPrimaryLabel(span, $"type '{typeName}' is {accessibility}", source)
            .Report();

    /// <summary> Reports a compile-time numeric literal overflow warning. </summary>
    public void ReportLiteralOverflowWarning(TextSpan span, string literalValue, string targetTypeName, string min, string max, SourceText? source = null) =>
        BuildWarning("MH3001", $"literal value '{literalValue}' overflows type '{targetTypeName}' (valid range is [{min}, {max}])", span, source)
            .WithPrimaryLabel(span, $"literal overflows '{targetTypeName}' at runtime", source)
            .WithHelp($"ensure the literal value fits within the range [{min}, {max}] to avoid unexpected runtime overflow")
            .Report();

    /// <summary> Reports an attempted division or remainder by zero in a constant expression or const declaration. </summary>
    public void ReportConstDivisionByZero(TextSpan span, SourceText? source = null) =>
        BuildError("MH1500", "attempted to divide by zero in a constant expression", span, source)
            .WithPrimaryLabel(span, "division by zero in constant", source)
            .WithHelp("constant expressions must evaluate to valid non-zero values at compile time")
            .Report();

    /// <summary> Reports that an expression in a const declaration cannot be evaluated at compile time. </summary>
    public void ReportInvalidConstExpression(TextSpan span, string message, SourceText? source = null) =>
        BuildError("MH1501", $"expression cannot be evaluated at compile time: {message}", span, source)
            .WithPrimaryLabel(span, "not a compile-time constant", source)
            .Report();

    /// <summary> Reports an attempt to invoke a method or operator expecting &amp;this on an r-value. </summary>
    public void ReportInvalidReceiverForByRefThis(TextSpan span, string calleeDesc, string receiverKind, SourceText? source = null) =>
        BuildError("MH2027", $"receiver expression for '{calleeDesc}' must be an addressable l-value when receiver is passed by reference ('{receiverKind}')", span, source)
            .WithPrimaryLabel(span, $"cannot pass r-value or temporary to '{receiverKind}' receiver", source)
            .WithHelp("assign the expression to a local variable or use a value receiver 'this'")
            .Report();

    /// <summary> Reports a warning when division by zero is detected in a runtime expression. </summary>
    public void ReportDivisionByZeroWarning(TextSpan span, SourceText? source = null) =>
        BuildWarning("MH3002", "division by zero detected; evaluation deferred to runtime", span, source)
            .WithPrimaryLabel(span, "division by zero will cause a runtime panic", source)
            .Report();

    /// <summary> Reports inconsistent term counts across elements in a collection expression. </summary>
    public void ReportInconsistentCollectionTermCount(TextSpan span, int actual, int expected, SourceText? source = null) =>
        BuildError("MH0568", $"inconsistent term count in collection expression: element has {actual} terms, expected {expected}", span, source)
            .WithPrimaryLabel(span, $"element has {actual} terms, expected {expected}", source)
            .Report();

    /// <summary> Reports that a collection type does not support with(...) trailer initialization. </summary>
    public void ReportCollectionMissingWithContract(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH0569", $"collection type '{typeName}' does not support 'with' initialization; missing 'CollectionWith' contract", span, source)
            .WithPrimaryLabel(span, "missing 'CollectionWith' operator implementation", source)
            .WithHelp($"implement the 'CollectionWith<TArgs...>' operator contract on '{typeName}'")
            .Report();

    /// <summary> Reports that a target type does not implement the Collection contract for the given term count. </summary>
    public void ReportCollectionMissingContract(TextSpan span, string typeName, int termCount, SourceText? source = null) =>
        BuildError("MH0570", $"type '{typeName}' does not implement 'Collection' contract with {termCount} terms", span, source)
            .WithPrimaryLabel(span, $"does not implement Collection with {termCount} terms", source)
            .Report();

    /// <summary> Reports that an expression in a for-in loop is not iterable. </summary>
    public void ReportTypeNotIterable(TextSpan span, string typeName, SourceText? source = null)
    {
        if (IsErrorOrUnresolved(typeName))
            return;

        BuildError("MH0571", $"type '{typeName}' is not iterable; missing 'Iterable' contract", span, source)
            .WithPrimaryLabel(span, $"type '{typeName}' is not iterable", source)
            .WithHelp($"implement the 'Iterable<TItem, TIterator>' operator contract on '{typeName}'")
            .Report();
    }

    /// <summary> Reports that yield was used outside a generator function returning an Iterator or Iterable. </summary>
    public void ReportInvalidYieldUsage(TextSpan span, SourceText? source = null) =>
        BuildError("MH0572", "'yield' can only be used in a function returning an Iterator or Iterable type", span, source)
            .WithPrimaryLabel(span, "invalid 'yield' usage", source)
            .WithHelp("ensure the enclosing function returns a type implementing 'Iterator<T>' or 'Iterable<T, ...>'")
            .Report();

    /// <summary> Reports a mismatch between yielded expression type and generator iterator item type. </summary>
    public void ReportYieldTypeMismatch(TextSpan span, string yieldType, string itemType, SourceText? source = null) =>
        BuildError("MH0573", $"yield expression of type '{yieldType}' cannot be assigned to iterator item type '{itemType}'", span, source)
            .WithPrimaryLabel(span, $"expected '{itemType}', found '{yieldType}'", source)
            .Report();

    /// <summary> Reports that a thrown type does not implement the Throwable interface. </summary>
    public void ReportTypeNotThrowable(TextSpan span, string typeName, string? label = null, SourceText? source = null)
    {
        if (IsErrorOrUnresolved(typeName))
            return;

        var display = label ?? typeName;
        BuildError("MH2030", $"type '{typeName}' is not throwable; must implement 'Throwable'", span, source)
            .WithPrimaryLabel(span, $"type '{display}' cannot be thrown", source)
            .WithHelp("implement interface 'Throwable' to throw values of this type")
            .Report();
    }

    /// <summary> Reports that an expression in a throw statement is a reference or pointer rather than a value. </summary>
    public void ReportThrowMustBeValueOrMoved(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH2032", $"exceptions must be thrown by value or moved; cannot throw reference or pointer '{typeName}' directly", span, source)
            .WithPrimaryLabel(span, "cannot throw reference or pointer directly", source)
            .WithHelp("throw an owned value of a type implementing 'Throwable' instead")
            .Report();

    /// <summary> Reports a bare re-throw statement used outside of a catch block. </summary>
    public void ReportBareThrowOutsideCatch(TextSpan span, SourceText? source = null) =>
        BuildError("MH2031", "a re-throw statement without an expression is only valid inside a catch block", span, source)
            .WithPrimaryLabel(span, "cannot re-throw outside a catch block", source)
            .Report();

    /// <summary> Reports use of a definitely uninitialized variable or field before assignment. </summary>
    public void ReportUseOfUninitializedValue(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH1000", $"use of uninitialized variable '{name}'", span, source)
            .WithPrimaryLabel(span, $"'{name}' is used before it has been initialized", source)
            .WithHelp("initialize the variable via a constructor, direct initializer 'new T { ... }', 'default', or piecewise field assignment")
            .Report();

    /// <summary> Reports an attempt to piecewise initialize a struct containing inaccessible fields. </summary>
    public void ReportStructCannotBePiecewiseInitialized(
        TextSpan span,
        string typeName,
        string fieldName,
        SourceText? source = null) =>
        BuildError("MH0574", $"struct '{typeName}' cannot be piecewise initialized because it contains inaccessible fields; use a constructor or default expression", span, source)
            .WithPrimaryLabel(span, $"field '{fieldName}' on '{typeName}' is inaccessible from this scope", source)
            .WithHelp($"construct '{typeName}' using a constructor or assign 'default'")
            .Report();

    /// <summary> Reports that a direct struct initializer omitted one or more fields. </summary>
    public void ReportDirectInitializerMissingField(
        TextSpan span,
        string typeName,
        string fieldName,
        SourceText? source = null) =>
        BuildError("MH0578", $"direct initializer for struct '{typeName}' must initialize all fields; missing field '{fieldName}'", span, source)
            .WithPrimaryLabel(span, $"missing initializer for field '{fieldName}'", source)
            .Report();

    /// <summary> Reports that a direct struct initializer assigned the same field multiple times. </summary>
    public void ReportDuplicateInitializerField(
        TextSpan span,
        string typeName,
        string fieldName,
        SourceText? source = null) =>
        BuildError("MH0578", $"field '{fieldName}' is initialized more than once in initializer for struct '{typeName}'", span, source)
            .WithPrimaryLabel(span, $"duplicate initializer for field '{fieldName}'", source)
            .Report();

    /// <summary> Reports an ambiguous module-qualified reference across duplicate-named modules. </summary>
    public void ReportAmbiguousModuleMember(
        TextSpan span,
        string moduleName,
        string memberName,
        SourceText? source = null,
        IReadOnlyList<AmbiguityCandidate>? candidates = null)
    {
        string betweenText = FormatBetweenClause(candidates);
        string msg = betweenText.Length > 0
            ? $"ambiguous reference '{moduleName}::{memberName}' matches multiple imported modules named '{moduleName}' {betweenText}; assign an alias to the compiler reference and import it with 'extern using <Alias>;'"
            : $"ambiguous reference '{moduleName}::{memberName}' matches multiple imported modules named '{moduleName}'; assign an alias to the compiler reference and import it with 'extern using <Alias>;'";
        var builder = BuildError("MH0575", msg, span, source)
            .WithPrimaryLabel(span, betweenText.Length > 0 ? $"ambiguous {betweenText}" : $"multiple imported '{moduleName}' modules export '{memberName}'", source);
        AddCandidateLabels(builder, candidates);
        builder.WithHelp($"pass an alias when referencing the project and add 'extern using <Alias>;' then use '<Alias>::{memberName}'")
            .Report();
    }

    /// <summary> Reports an <c>extern using</c> directive referencing an undefined compiler module alias. </summary>
    public void ReportUndefinedExternModuleAlias(
        TextSpan span,
        string aliasName,
        SourceText? source = null) =>
        BuildError("MH0576", $"extern module alias '{aliasName}' is not defined by the compilation references", span, source)
            .WithPrimaryLabel(span, $"'{aliasName}' is not a known compiler module alias", source)
            .WithHelp($"pass '--reference-project {aliasName}=<path>' (or alias it in .mhpr ProjectsReferenced) before using 'extern using {aliasName};'")
            .Report();

    /// <summary> Reports conflicting interface conformances on the same type definition, base clause, or module. </summary>
    public void ReportConflictingInterfaceConformance(
        TextSpan span,
        string typeName,
        string interfaceName,
        string reason,
        SourceText? source = null) =>
        BuildError("MH0565", $"conflicting conformance of '{typeName}' to '{interfaceName}': {reason}", span, source)
            .WithPrimaryLabel(span, reason, source)
            .Report();

    /// <summary> Reports an interface conformance that exists but is inaccessible from the current scope. </summary>
    public void ReportInaccessibleInterfaceConformance(
        TextSpan span,
        string typeName,
        string interfaceName,
        string visibility,
        SourceText? source = null) =>
        BuildError("MH0566", $"conformance of '{typeName}' to '{interfaceName}' is {visibility} and inaccessible in this context", span, source)
            .WithPrimaryLabel(span, $"{visibility} conformance '{typeName} : {interfaceName}' cannot be used here", source)
            .Report();

    /// <summary> Reports an ambiguous interface conformance across multiple imported modules. </summary>
    public void ReportAmbiguousInterfaceConformance(
        TextSpan span,
        string typeName,
        string interfaceName,
        IReadOnlyList<string> candidateModules,
        SourceText? source = null) =>
        BuildError("MH0567", $"ambiguous conformance of '{typeName}' to '{interfaceName}'; multiple imported modules provide an implementation ({string.Join(", ", candidateModules)})", span, source)
            .WithPrimaryLabel(span, $"multiple '{interfaceName}' implementations available for '{typeName}'", source)
            .WithHelp($"disambiguate with '<expr> as <Module>::{interfaceName}' or '<{typeName} as <Module>::{interfaceName}>'")
            .Report();

    /// <summary> Reports that an unsized (DST) type is used in a position requiring a statically sized type. </summary>
    public void ReportUnsizedTypeNotAllowed(
        TextSpan span,
        string typeName,
        string contextDescription,
        SourceText? source = null) =>
        BuildError("MH0580", $"unsized type '{typeName}' cannot be used {contextDescription}", span, source)
            .WithPrimaryLabel(span, $"'{typeName}' is unsized and requires a statically sized type {contextDescription}", source)
            .WithHelp($"wrap it behind an indirection ('&{typeName}', '{typeName}&', '{typeName}*') or 'Box<{typeName}>'")
            .Report();

    /// <summary> Reports a generic type argument or conformance violating a <c>Sized</c> / <c>Unsized</c> / <c>Layout</c> constraint. </summary>
    public void ReportGenericConstraintNotSized(
        TextSpan span,
        string typeName,
        string paramName,
        string targetName,
        string requiredBound,
        SourceText? source = null) =>
        BuildError("MH0581", $"type '{typeName}' does not satisfy the '{requiredBound}' constraint on '{paramName}' of '{targetName}'", span, source)
            .WithPrimaryLabel(span, $"expected '{requiredBound}', got '{typeName}'", source)
            .WithHelp(requiredBound == "Sized"
                ? $"add ': Layout' or ': Unsized' to '{paramName}' if dynamically sized types should be accepted, or pass a reference/Box"
                : $"provide an unsized type for '{paramName}'")
            .Report();

    /// <summary> Reports a derived struct/class adding fields after an unsized base or inheriting multiple unsized bases. </summary>
    public void ReportDerivedTypeAddsFieldsAfterUnsizedBase(
        TextSpan span,
        string derivedName,
        string unsizedBaseName,
        string reason,
        SourceText? source = null) =>
        BuildError("MH0582", $"type '{derivedName}' cannot inherit unsized base '{unsizedBaseName}': {reason}", span, source)
            .WithPrimaryLabel(span, reason, source)
            .Report();

    /// <summary> Reports invalid <c>dyn</c> placement (e.g. wrapping <c>Unsized</c> types or inside <c>&amp;dyn</c>/<c>*dyn</c>). </summary>
    public void ReportInvalidInterfaceOrDynUsage(
        TextSpan span,
        string message,
        string label,
        string help,
        SourceText? source = null) =>
        BuildError("MH0583", message, span, source)
            .WithPrimaryLabel(span, label, source)
            .WithHelp(help)
            .Report();

    /// <summary> Reports an invalid declaration site for a <c>: this</c> generic parameter. </summary>
    public void ReportInvalidThisGenericParameterPlacement(
        TextSpan span,
        string paramName,
        SourceText? source = null) =>
        BuildError("MH0584", $"': this' generic parameter '{paramName}' can only be declared on an interface or method", span, source)
            .WithPrimaryLabel(span, $"invalid ': this' generic parameter on non-interface type or standalone function", source)
            .WithHelp("move ': this' onto an interface or method generic parameter list, or use a regular type parameter")
            .Report();

    /// <summary> Reports a type argument that does not strictly match the implementing or constrained <c>this</c> type. </summary>
    public void ReportThisGenericArgumentMismatch(
        TextSpan span,
        string paramName,
        string targetName,
        string expectedType,
        string actualType,
        SourceText? source = null) =>
        BuildError("MH0585", $"type argument '{actualType}' for 'this' parameter '{paramName}' on '{targetName}' must exactly match '{expectedType}'", span, source)
            .WithPrimaryLabel(span, $"expected '{expectedType}', got '{actualType}'", source)
            .WithHelp($"pass '{expectedType}' for '{paramName}' (exact type identity is required, not a base type or unrelated type)")
            .Report();

    /// <summary> Reports an unparameterized reference to a <c>: this</c> generic interface outside a base clause or generic constraint. </summary>
    public void ReportMissingExplicitThisTypeArgument(
        TextSpan span,
        string ifaceName,
        string paramName,
        SourceText? source = null) =>
        BuildError("MH0586", $"interface '{ifaceName}' requires an explicit type argument for 'this' parameter '{paramName}'", span, source)
            .WithPrimaryLabel(span, $"missing concrete type argument for '{paramName}'", source)
            .WithHelp($"specify the concrete type explicitly, e.g. '{ifaceName}<MyType>'")
            .Report();

    /// <summary> Reports calling a generic method with a <c>: this</c> type parameter on a type-erased <c>dyn</c> receiver. </summary>
    public void ReportDynThisGenericMethodCallNotAllowed(
        TextSpan span,
        string methodName,
        string ifaceName,
        SourceText? source = null) =>
        BuildError("MH0587", $"cannot call method '{methodName}' requiring a ': this' generic parameter on type-erased 'dyn {ifaceName}'", span, source)
            .WithPrimaryLabel(span, $"concrete type for ': this' parameter is only known in runtime metadata", source)
            .WithHelp($"declare the ': this' parameter on interface '{ifaceName}<T : this>' or call '{methodName}' on a statically known type")
            .Report();

    /// <summary> Reports <c>new</c> creation when allocation arguments or type arguments do not match any user operator and no compiler fallback applies. </summary>
    public void ReportNoMatchingAllocationOperator(
        TextSpan span,
        string keyword,
        string typeName,
        string operatorName,
        SourceText? source = null) =>
        BuildError("MH0591", $"no matching '{operatorName}' operator found for '{keyword}' on type '{typeName}'", span, source)
            .WithPrimaryLabel(span, $"missing matching '{operatorName}' operator", source)
            .WithHelp($"implement '[OperatorFunction(\"{operatorName}\")]' with a matching signature or omit allocation arguments")
            .Report();

    /// <summary> Reports <c>new</c> object creation on a type that does not derive from <c>ValueType</c> and implements no matching operator. </summary>
    public void ReportObjectCreationNotSupported(
        TextSpan span,
        string keyword,
        string typeName,
        string valTypeName,
        string operatorName,
        SourceText? source = null) =>
        BuildError("MH0589", $"type '{typeName}' does not derive from '{valTypeName}' and does not implement '{operatorName}' for '{keyword}'", span, source)
            .WithPrimaryLabel(span, $"missing '{operatorName}' operator for '{typeName}'", source)
            .WithHelp($"inherit '{valTypeName}' or implement '[OperatorFunction(\"{operatorName}\")]' on '{typeName}'")
            .Report();

    /// <summary> Reports a generic type argument that does not satisfy an explicit interface or ownership constraint. </summary>
    public void ReportGenericConstraintViolation(
        TextSpan span,
        string typeName,
        string paramName,
        string targetName,
        string requiredConstraint,
        SourceText? source = null) =>
        BuildError("MH0590", $"type '{typeName}' does not satisfy constraint '{requiredConstraint}' on generic parameter '{paramName}' of '{targetName}'", span, source)
            .WithPrimaryLabel(span, $"expected '{requiredConstraint}', got '{typeName}'", source)
            .Report();

    /// <summary> Reports an attempt to branch out of a finally block via return, break, or continue. </summary>
    public void ReportControlLeavesFinally(TextSpan span, string kind, SourceText? source = null) =>
        BuildError("MH2033", $"control cannot leave the body of a finally clause with '{kind}'", span, source)
            .WithPrimaryLabel(span, $"'{kind}' not allowed in finally clause", source)
            .WithHelp("remove the branch statement from the finally clause")
            .Report();

    /// <summary> Reports an alias type (<c>&amp;T</c> or <c>*T</c>) used outside a local variable declaration. </summary>
    public void ReportAliasNotAllowedOutsideLocal(TextSpan span, string contextDescription, SourceText? source = null) =>
        BuildError("MH0592", $"alias type '&T' / '*T' is not allowed {contextDescription}", span, source)
            .WithPrimaryLabel(span, $"alias type not allowed {contextDescription}", source)
            .WithHelp("use a reference ('T&', 'T mut&') or pointer ('T*', 'T mut*') outside local variable declarations")
            .Report();

    /// <summary> Reports an alias type used as the target of an <c>extension</c> block. </summary>
    public void ReportAliasNotAllowedAsExtensionTarget(TextSpan span, SourceText? source = null) =>
        BuildError("MH0593", "alias type cannot be an extension target", span, source)
            .WithPrimaryLabel(span, "extension target cannot be an alias type", source)
            .WithHelp("extend 'T' or its reference type 'T&' / 'T mut&' instead")
            .Report();

    /// <summary>
    /// Reports a field-adding derived type attempting to inherit a <c>Self</c>-returning method
    /// from a <c>derived</c> base interface without overriding it.
    /// </summary>
    public void ReportDerivedSelfMethodNeedsOverride(
        TextSpan span,
        string derivedTypeName,
        string baseOwnerName,
        string methodName,
        string baseReturnType,
        string interfaceName,
        SourceText? source = null,
        TextSpan? baseMethodSpan = null,
        SourceText? baseMethodSource = null)
    {
        var builder = BuildError(
                "MH0594",
                $"type '{derivedTypeName}' adds instance fields and cannot inherit base method '{baseOwnerName}.{methodName}' returning '{baseReturnType}' for 'derived' interface '{interfaceName}'; override '{methodName}' explicitly",
                span,
                source)
            .WithPrimaryLabel(span, $"'{derivedTypeName}' adds fields so inherited '{baseOwnerName}.{methodName}' cannot return '{derivedTypeName}'", source)
            .WithHelp($"declare an explicit 'override' or implementing method for '{methodName}' returning '{derivedTypeName}' on '{derivedTypeName}'");

        if (baseMethodSpan is { } bSpan)
            builder.WithSecondaryLabel(bSpan, $"inherited method declared here returning '{baseReturnType}'", baseMethodSource);

        builder.Report();
    }

    /// <summary> Reports invalid placement or mismatched signature for <c>derived</c> generic arguments or <c>override</c> methods. </summary>
    public void ReportInheritanceOrOverrideError(
        TextSpan span,
        string message,
        SourceText? source = null,
        TextSpan? relatedSpan = null,
        SourceText? relatedSource = null,
        string? relatedLabel = null,
        string? help = null)
    {
        var builder = BuildError("MH0595", message, span, source)
            .WithPrimaryLabel(span, message, source);

        if (relatedSpan is { } rSpan)
            builder.WithSecondaryLabel(rSpan, relatedLabel ?? "related declaration here", relatedSource);

        if (help is not null)
            builder.WithHelp(help);

        builder.Report();
    }

    /// <summary> Reports an invalid <c>literal</c> conversion function signature (parameter kind or return type rule). </summary>
    public void ReportInvalidLiteralFunction(
        TextSpan span,
        string message,
        SourceText? source = null,
        string? help = null)
    {
        var builder = BuildError("MH0596", message, span, source)
            .WithPrimaryLabel(span, message, source);

        if (help is not null)
            builder.WithHelp(help);

        builder.Report();
    }

    /// <summary> Reports a suffixed literal whose suffix does not resolve to any matching literal conversion function. </summary>
    public void ReportUnresolvedLiteralSuffix(
        TextSpan span,
        string suffix,
        Resolution.CompileTimeLiteralKind literalKind,
        bool existsWithDifferentKind,
        SourceText? source = null)
    {
        string kindText = literalKind switch
        {
            Resolution.CompileTimeLiteralKind.Int => "integer",
            Resolution.CompileTimeLiteralKind.Float => "float",
            Resolution.CompileTimeLiteralKind.Str => "string",
            Resolution.CompileTimeLiteralKind.Char => "char",
            _ => "literal"
        };

        string message = existsWithDifferentKind
            ? $"literal suffix '{suffix}' does not accept a {kindText} literal"
            : $"unknown literal suffix '{suffix}' for {kindText} literal";

        BuildError("MH2039", message, span, source)
            .WithPrimaryLabel(span, message, source)
            .Report();
    }

    /// <summary> Reports an attempt to derive from or implement a sealed or cross-module closed type. </summary>
    public void ReportCannotDeriveFromSealedOrClosedType(
        TextSpan span,
        string baseTypeName,
        Resolution.TypeKind baseTypeKind,
        bool isClosed,
        SourceText? source = null,
        TextSpan? baseDeclSpan = null,
        SourceText? baseDeclSource = null)
    {
        string kindText = baseTypeKind switch
        {
            Resolution.TypeKind.Struct => "struct",
            Resolution.TypeKind.Class => "class",
            Resolution.TypeKind.Interface => "interface",
            Resolution.TypeKind.Enum => "enum",
            Resolution.TypeKind.Union => "union",
            _ => "type"
        };

        string message = isClosed
            ? $"cannot derive from or implement closed {kindText} '{baseTypeName}' from another module"
            : $"cannot derive from sealed {kindText} '{baseTypeName}'";

        var builder = BuildError("MH0597", message, span, source)
            .WithPrimaryLabel(span, isClosed ? $"'{baseTypeName}' is closed to its declaring module" : $"'{baseTypeName}' is sealed", source);

        if (baseDeclSpan is { } declSpan)
            builder.WithSecondaryLabel(declSpan, $"'{baseTypeName}' declared here", baseDeclSource);

        builder.WithHelp(isClosed
            ? $"mark '{baseTypeName}' as 'unsealed' to allow cross-module derivation or implementation"
            : $"mark '{baseTypeName}' as 'closed' (same module) or 'unsealed' (all modules) to allow deriving");

        builder.Report();
    }

    /// <summary> Reports an attempt to invoke an <c>unsafeonly</c> operation outside of an <c>unsafe</c> context. </summary>
    public void ReportUnsafeOnlyRequiresUnsafeContext(
        TextSpan span,
        string operationKind,
        string targetName,
        SourceText? source = null,
        TextSpan? declSpan = null,
        SourceText? declSource = null)
    {
        string message = $"{operationKind} '{targetName}' is 'unsafeonly' and requires an 'unsafe' context";
        var builder = BuildError("MH2040", message, span, source)
            .WithPrimaryLabel(span, "requires an 'unsafe' block or enclosing 'unsafe'/'unsafeonly' function", source);

        if (declSpan is { } ds)
            builder.WithSecondaryLabel(ds, $"'{targetName}' declared 'unsafeonly' here", declSource);

        builder.WithHelp("wrap this operation in an 'unsafe { ... }' block or mark the enclosing function 'unsafe' or 'unsafeonly'");
        builder.Report();
    }

    /// <summary> Reports a missing or uninferred generic/literal argument on a direct invocation or reference. </summary>
    public void ReportMissingGenericArguments(
        TextSpan span,
        string targetName,
        string paramName,
        bool isLiteralParam,
        SourceText? source = null,
        TextSpan? declSpan = null,
        SourceText? declSource = null)
    {
        string msg = isLiteralParam
            ? $"cannot infer literal generic argument '{paramName}' for '{targetName}'; pass it explicitly with '::<...>' or use a literal suffix"
            : $"cannot infer type argument for generic parameter '{paramName}' of '{targetName}'; specify generic arguments explicitly";

        var builder = BuildError("MH2041", msg, span, source)
            .WithPrimaryLabel(span, isLiteralParam ? $"missing literal generic argument for '{paramName}'" : $"cannot infer generic argument '{paramName}'", source);

        if (declSpan is { } ds)
            builder.WithSecondaryLabel(ds, $"'{targetName}' declared here", declSource);

        if (isLiteralParam)
            builder.WithHelp($"use a suffixed literal (e.g. '42{targetName}') or pass a compile-time literal argument (e.g. '{targetName}::<42>()')");

        builder.Report();
    }

    /// <summary> Reports an explicit generic argument whose kind or value does not satisfy a literal generic parameter. </summary>
    public void ReportInvalidLiteralGenericArgument(
        TextSpan span,
        string targetName,
        string paramName,
        string expectedLiteralKind,
        string foundName,
        SourceText? source = null)
    {
        string msg = $"generic argument '{foundName}' for literal parameter '{paramName}' of '{targetName}' must be a {expectedLiteralKind} literal";
        BuildError("MH2042", msg, span, source)
            .WithPrimaryLabel(span, $"expected {expectedLiteralKind} literal for '{paramName}'", source)
            .Report();
    }

    /// <summary> Reports an ambiguous symbol reference or overloaded call, identifying all conflicting candidates. </summary>
    public void ReportAmbiguousSymbolReference(
        TextSpan span,
        string symbolName,
        bool isCall,
        IReadOnlyList<AmbiguityCandidate> candidates,
        SourceText? source = null)
    {
        string betweenText = FormatBetweenClause(candidates);
        string subject = isCall ? $"call to '{symbolName}'" : $"reference to '{symbolName}'";
        string msg = betweenText.Length > 0
            ? $"{subject} is ambiguous {betweenText}"
            : $"{subject} is ambiguous between multiple declarations";

        var builder = BuildError("MH2043", msg, span, source)
            .WithPrimaryLabel(span, betweenText.Length > 0 ? $"ambiguous {betweenText}" : $"ambiguous {subject}", source);
        AddCandidateLabels(builder, candidates);
        builder.Report();
    }

    /// <summary> Reports a generic argument count mismatch when invoking or referencing a generic function/method. </summary>
    public void ReportGenericArityMismatch(
        TextSpan span,
        string targetName,
        int expectedCount,
        int actualCount,
        SourceText? source = null)
    {
        string msg = $"'{targetName}' expects {expectedCount} generic argument{(expectedCount == 1 ? "" : "s")}, but received {actualCount}";
        BuildError("MH2044", msg, span, source)
            .WithPrimaryLabel(span, $"expected {expectedCount} generic argument{(expectedCount == 1 ? "" : "s")}, got {actualCount}", source)
            .Report();
    }

    public void ReportInvalidCast(
        TextSpan span,
        string sourceTypeName,
        string targetTypeName,
        string? sourceLabel = null,
        string? targetLabel = null,
        SourceText? source = null)
    {
        string srcDisp = sourceLabel ?? sourceTypeName;
        string dstDisp = targetLabel ?? targetTypeName;
        BuildError("MH2045", $"cannot cast expression of type '{sourceTypeName}' to '{targetTypeName}'", span, source)
            .WithPrimaryLabel(span, $"no conversion from '{srcDisp}' to '{dstDisp}'", source)
            .WithHelp("implement 'ExplicitCast<TTarget>' or ensure the types are compatible")
            .Report();
    }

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
