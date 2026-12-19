# Diagnostics System Guide

The `src/Maho/Diagnostics` folder owns the compiler's internal diagnostic model and thread-safe reporting engine. Lexer, parser, and semantic passes emit diagnostics here before they are projected into public `DiagnosticInfo` records for CLI, JSON, and LSP consumers.

---

## 1. Files in this Folder

- `DiagnosticKind.cs`: internal severity enum (`Info = 0`, `Warning = 1`, `Error = 2`, `Hint = 3`).
- `Diagnostic.cs`: rich internal diagnostic payload with primary span, labels, notes, help hints, suggestions, and macro expansion origin.
- `DiagnosticBuilder.cs`: fluent builder for constructing multi-span diagnostics with notes, help, and suggestions.
- `DiagnosticLabel.cs`: primary (`^^^^`) and secondary (`----`) span labels.
- `DiagnosticSuggestion.cs`: machine-applicable or human-guided code-fix suggestions.
- `DiagnosticText.cs`: deferred source-backed or synthetic text used during formatting.
- `DiagnosticsManager.cs` & `DiagnosticsManager.Semantics.cs`: thread-safe collector (`Lock gate`), centralized factory methods, span eviction (`RemoveInSpan` for incremental body re-resolution), and deterministic ordering (`SortSince` for parallel passes).

---

## 2. Severity Levels

| Severity | Wire Value | CLI (`mahoc` / `miryo`) | LSP |
| :--- | :--- | :--- | :--- |
| `Info` | `0` | Rendered in cyan; counted in `Info:` / `info:` stats. | Severity `3` (`Information`). |
| `Warning` | `1` | Rendered in yellow; counted in `Warnings:` / `warnings:` stats; promoted by `-Werror`. | Severity `2` (`Warning`). |
| `Error` | `2` | Rendered in red; fails compilation; counted in `Errors:` / `errors:` stats. | Severity `1` (`Error`). |
| `Hint` | `3` | **Omitted** from CLI text/pretty output and not counted in `Info` stats; preserved in JSON output (`"hint"`). | Severity `4` (`Hint`) with `"tags": [1]` (`DiagnosticTag.Unnecessary`, faded text). |

Currently `MH4001` (unused parameter) and `MH4002` (unnecessary pure initialization) emit `Hint` severity.

---

## 3. Thread Safety & Determinism

- `DiagnosticsManager` guards mutations, `Count`, `HasErrors`, `RemoveInSpan`, and `SortSince` with `Lock gate`.
- Parallel semantic passes (`VisibilityAnalysisPass`, `ControlFlowAnalysisPass`, `LifetimeAnalysisPass`, `SafetyAnalysisPass`) snapshot `int diagStart = context.Diagnostics.Count;` before `Parallel.For` and call `context.Diagnostics.SortSince(diagStart);` afterward.
- `SortSince` orders deterministically by `(Source.FilePath, Span.Start, Span.End, DiagnosticCode, Kind desc, Message)` so CLI/LSP/test output is reproducible across runs.
- Incremental body re-resolution calls `RemoveInSpan(oldSource, oldBodySpan)` to evict stale diagnostics for dirty bodies without re-running clean files.

---

## 4. Rich Diagnostic Structure & Builder

```csharp
diagnostics.BuildError("MH0530", $"Type '{name}' is already declared.", redeclSpan, redeclSource)
    .WithPrimaryLabel(redeclSpan, "redeclared here as non-partial")
    .WithSecondaryLabel(firstSpan, "previous declaration is here")
    .WithHelp("Add the 'partial' modifier to all declarations if this type is split across multiple files.")
    .Report();
```

For the complete list of active diagnostic codes (`MH0000`–`MH9001`), see [`diagnostic-codes.md`](diagnostic-codes.md).
