# Maho Core Compiler Library Guide

`src/Maho` is the reusable compiler library (`net11.0`). It owns source text modeling, lexing, parsing, AST syntax nodes (with zero-reflection child visitors), diagnostics, metadata scaffolding, macro expansion, incremental body re-resolution, and the 10-pass semantic resolution pipeline.

---

## 1. Folder Map

- `Text/` ([`source-text.md`](source-text.md)): UTF-8 source buffer, line indexing, and span arithmetic.
- `Syntax/` ([`syntax.md`](syntax.md)): Lexer, recursive-descent/Pratt parser, AST hierarchy, and generated `ISyntaxChildVisitor` traversal (`SyntaxSpan.Children.cs`).
- `Diagnostics/` ([`diagnostics.md`](diagnostics.md)): Thread-safe `DiagnosticsManager`, `DiagnosticBuilder`, `Error`/`Warning`/`Info`/`Hint` severity, `RemoveInSpan`, and deterministic `SortSince`.
- `Analysis/` ([`analysis.md`](analysis.md)): Public `Compilation`, `AnalysisSession`, `MahoCompiler`, `CompilationOptions`, `CompilationPhaseTimers`, and NativeAOT-safe JSON serialization (`MahoJsonContext`).
- `Metadata/`: Metadata protocol scaffolding (`MetadataContextBuilder`) for future compiled module symbol tables.
- `Resolution/`: Semantic symbols, `ResolvedTree`, `ResolutionContext`, `Incremental/` (`FileSignatureHasher`), `Const/`, `Macros/`, `ControlFlow/`, `Ownership/`, and `Passes/`.

---

## 2. Semantic Resolution Pipeline (`Resolver`)

After parallel syntax loading (`Parallel.For`), `Resolver` runs Phase-1 macro staging followed by **10 resolution passes** in strict dependency order:

```text
1. MacroExpansionPass          (sequential)
2. SymbolDiscoveryPass         (sequential)
3. IntrinsicDiscoveryPass      (sequential)
4. DeclarationResolutionPass   (sequential)
5. ExpressionResolutionPass    (sequential)
6. VisibilityAnalysisPass      (parallel >= 16 items, SortSince)
7. ConstAnalysisPass           (sequential)
8. ControlFlowAnalysisPass     (parallel >= 16 items, SortSince)
9. LifetimeAnalysisPass        (parallel >= 16 items, per-worker OwnershipTypeClassifier, SortSince)
10. SafetyAnalysisPass         (parallel >= 16 items, usage hints, SortSince)
```

### Parallel Execution & Determinism
- Passes 6, 8, 9, and 10 operate independently per callable/type/item once `items.Count >= 16`.
- Each worker uses an isolated pass instance (and in Pass 9/10, an isolated `OwnershipTypeClassifier`).
- `ControlFlowGraph` and `OwnershipFacts` results are merged sequentially in index order after `Parallel.For`.
- Newly emitted diagnostics are sorted deterministically via `DiagnosticsManager.SortSince(startIndex)` by `(Source.FilePath, Span.Start, Span.End, DiagnosticCode, Kind desc, Message)`.

### Incremental Body Re-Resolution (`Resolver.ResolveIncremental`)
- When only non-`const`, non-macro function/method bodies change (verified via `FileSignatureHasher.Compute` comparing signature hashes), `ResolveIncremental` evicts stale per-body state (`ClearCallableBodyState`, `ResolvedTree.RemoveInSpan`, `DiagnosticsManager.RemoveInSpan`, `Scope.ClearBodyLocals`) and re-runs only Passes 5–10 on the dirty bodies via single-body entry points.
- Any signature change, macro file edit, `const` edit, or option change cleanly falls back to full `Resolve`.

---

## 3. Pass Responsibilities

1. **`MacroExpansionPass`**: Hygienic syntactic and procedural macro expansion (`HygieneId`), recursion limits, and macro invocation tracebacks.
2. **`SymbolDiscoveryPass`**: Builds the namespace trie, lexical scopes, symbols, modifiers, `partial` merging, `global using` and `global alias` directives (cross-file), `[module: ...]` attributes, `#pragma toplevel`, and `#pragma managed enable|disable` (source file overrides project/CLI flag; conflicting pragmas emit `MH0166`).
3. **`IntrinsicDiscoveryPass`**: Validates intrinsic attributes (`[IntrinsicType]`, `[OperatorFunction]`, `[IntrinsicFunction]`, `[IntrinsicProperty]`, `[CallingConvention]`, `[Export]`), checks topological ABI layouts, and catalogs operator traits (including managed counterparts such as `ManagedNew`, `ManagedConstructor`, `Finalizer`, `ManagedAddition`, etc.).
4. **`DeclarationResolutionPass`**:
   - **Type Hierarchy**: `Struct : Object` and `Class : Object` (with `Object`/`Class` optional in unmanaged-only compilations with no classes). All structs implicitly derive from `Struct`. Multiple class inheritance uses C3 linearization and ancestor deduplication.
   - **Managed / Unmanaged Isolation**: `managed struct`, `managed enum` (including payload-less), `managed union`, `managed trait`, and `class` (redundant `managed class` warns `MH3003`). `AllowManaged` defaults to `true` (static analysis skips GC runtime if unused); `AllowManaged = false` enforces unmanaged-only boundaries up front (`MH2047`). Unmanaged structs cannot hold managed fields (`MH0623`), managed types cannot hold unsized fields (`MH0626`), and `ManagedReference` (`ref T`) is stack-only (`MH0625`).
   - **Trait Terminology & Segregation**: Unmanaged traits accept only unmanaged types (`MH0624` on runtime coercion/reference casts); `Sized`/`Transfer`/`Copy`/`Move`/`Layout` remain usable in `where` bounds for zero-cost monomorphization.
   - **Modifiers & Fields**: Instance fields are mutable according to binding mutability; `readonly` marks instance fields always immutable (rejected outside instance fields). `static` is storage/lifetime only (disallowed on functions).
   - **Calling Conventions & Exports**: Validates `[CallingConvention(CallingAbi.*)]` (`MH0628`) and `[Export]` (`MH0629`). `[Export]` forbids explicit visibility modifiers, requires top-level concrete non-instance non-generic functions, and enforces globally unique unmangled names. Foreign ABIs (`C`, `StdCall`, `FastCall`, `SysV64`, `Win64`, `VectorCall`) on `extern`/`[Export]` forbid `this` receivers, generics, and managed parameter/return types (raw pointers `T*` remain allowed). `CallingAbi.Maho` permits managed types when `AllowManaged` is enabled.
   - **Module Attributes**: Resolves and validates `[module: ...]` attributes (`MH0167`).
5. **`ExpressionResolutionPass`**: Expression typing, operator dispatch, eager retroactive literal collapsing, closures, two-phase allocation (`New`/`ManagedNew` without type generics, lifetime generics permitted), `ref T` (`ManagedReference`), implicit `Struct -> Object` upcast (gated on `AllowManaged`), and per-call-site rejection of generic methods on trait objects (`MH0627`).
6. **`VisibilityAnalysisPass`**: Enforces `private` (`MH0520`), `protected` (`MH0521`), `internal` (`MH0522`), and type accessibility (`MH0523`).
7. **`ConstAnalysisPass`**: Evaluates pure compile-time expressions using arbitrary-precision integers and propagates `const` values before CFG analysis.
8. **`ControlFlowAnalysisPass`**: Builds CFGs, detects unreachable/dead code (`MH3004`), checks return completeness (`MH1010`) and divergence (`MH1011`), and defaults remaining unconstrained global/field literals.
9. **`LifetimeAnalysisPass`**: Lowers executable bodies into ownership IR, runs `MoveAnalysis`, `BorrowAnalysis`, `BorrowEscapeAnalysis`, and `DropElaborator`. Class instances are GC-traced handles (compiler does not emit drop calls for `Finalize()`); managed value types retain stack-owned `Finalize()` drop calls unless boxed.
10. **`SafetyAnalysisPass`**: Verifies `unsafeonly`/`unsafe` contexts (`MH2040`), emits unused local warnings (`MH3005`), and emits editor `Hint` diagnostics for unused parameters (`MH4001`) and unnecessary pure initializations (`MH4002`).

---

## 4. Related Guides
- [`lifetime-analysis.md`](lifetime-analysis.md)
- [`language-theory.md`](language-theory.md)
- [`diagnostics.md`](diagnostics.md) & [`diagnostic-codes.md`](diagnostic-codes.md)
- [`analysis.md`](analysis.md)
- [`syntax.md`](syntax.md)
