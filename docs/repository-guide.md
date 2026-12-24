# Maho Repository Guide

This directory is the "where do I go next?" map for the repository.

The root [`README.md`](../README.md) covers building, running, and quick-start commands. Use this guide to jump directly to the subsystem that owns the behavior you are looking at.

## Repository Shape

- [`source-tree.md`](source-tree.md): project layout across `src/` (`Maho`, `MahoCli`, `MahoServer`, `MahoServerHost`, `MahoServerManager`, `Miryo`, `MiryoUpdate`), `tests/`, and `Samples/TestStd`.
- [`miryo.md`](miryo.md): project/workspace manager (`miryo`), `.mhpr` projects, `.mrws` workspaces, `resolve-context`, and `miryo.config`.
- [`cli.md`](cli.md): `mahoc` CLI flags, profiling, diagnostic routing, and terminal rendering.
- [`compiler-library.md`](compiler-library.md): core `Maho` architecture, 10-pass resolver, parallel passes, and incremental body re-resolution.

## Go Here When...

- You want project scaffolding, `.mhpr`/`.mrws` configuration, project references, or build commands → [`miryo.md`](miryo.md)
- You want `mahoc` argument parsing, `--profile`, or diagnostic output routing → [`cli.md`](cli.md)
- You want the public analysis API, `CompilationOptions`, phase timers, or JSON contracts → [`analysis.md`](analysis.md)
- You want diagnostic creation, `Error`/`Warning`/`Info`/`Hint` severity, or terminal rendering → [`diagnostics.md`](diagnostics.md) and [`diagnostic-codes.md`](diagnostic-codes.md)
- You want source text loading, UTF-8 line lookup, or span math → [`source-text.md`](source-text.md)
- You want syntax tree layout and zero-reflection `ISyntaxChildVisitor` traversal → [`syntax.md`](syntax.md)
- You want AST category references → [`syntax-declarations.md`](syntax-declarations.md), [`syntax-expressions.md`](syntax-expressions.md), [`syntax-fragments.md`](syntax-fragments.md), [`syntax-statements.md`](syntax-statements.md)
- You want formal lexical grammar, precedence, language features, and resolution rules → [`language-theory.md`](language-theory.md)
- You want the ownership IR, implicit Copy/Move, borrow/escape checks, or drop elaboration → [`lifetime-analysis.md`](lifetime-analysis.md)
- You want the Eisho binary metadata schema, tables, heaps, or `eisho-dump` → [`eisho-metadata.md`](eisho-metadata.md)
- You want the EIL bytecode format, opcodes, intrinsics, mangling, or verifier rules → [`eil-specification.md`](eil-specification.md)
- You want the Maho → Eisho lowering pipeline, `ModuleInit`, or `EIxxxx` diagnostics → [`lowering.md`](lowering.md)

## End-to-End Frontend Pipeline

1. **Build Orchestration (`Miryo` / `miryo`)**
   - Parses `.mrws` workspaces and `.mhpr` projects (resolving `AllowManaged`, `TargetOs`/`TargetArch`, `Export`, `ProjectsReferenced`, `GlobalAliases`).
   - Schedules topological execution tiers and invokes `mahoc` over a named result pipe.
   - Launches LSP / daemon commands through `server-manager` so `Miryo`'s NativeAOT binary stays decoupled from `MahoServer`.
2. **Compiler Driver & Server IPC (`MahoCli` / `mahoc`, `MahoServer`, `MahoServerHost`)**
   - `mahoc` operates on `.mh` files/directories with zero `.mhpr` coupling.
   - Connects to the persistent `maho-server` daemon over named pipes / domain sockets (skipping cold-start waits when no daemon is registered via `CompilerServerRegistry.IsRegistered`).
3. **Syntax Phase (Parallel Lexing + Parsing)**
   - Files are read, lexed, and parsed in parallel via `Parallel.For` into `SyntaxTree` objects.
   - `SyntaxSpan` uses generated `ISyntaxChildVisitor` traversal (zero reflection, NativeAOT-safe).
   - Recorded under `CompilationPhaseTimers.Syntax` (with per-stage I/O, lex, and parse sums when `--profile` / `--timings` is enabled).
4. **Phase-1 Macro Staging & Semantic Analysis (`Resolver`)**
   - Supports full resolution and incremental body-only re-resolution (`Resolver.ResolveIncremental`) using `FileSignatureHasher` when only non-`const`, non-macro callable bodies change.
   - Executes 10 passes in strict dependency order (passes 6, 8, 9, and 10 run in parallel above `ParallelThreshold = 16` with deterministic `DiagnosticsManager.SortSince`):
     1. `MacroExpansionPass` — hygienic syntactic and procedural macro expansion.
     2. `SymbolDiscoveryPass` — namespaces, scopes, types, functions, `global using`/`global alias`, `[module: ...]`, `#pragma managed`.
     3. `IntrinsicDiscoveryPass` — intrinsic attributes (`CallingConvention`, `Export`, `IntrinsicType`, `OperatorFunction`, etc.), ABI checks, and operator catalog.
     4. `DeclarationResolutionPass` — type binding, C3 base linearization, `Struct`/`Class`/`Object` hierarchy, `managed`/`Unmanaged` isolation, `readonly` fields, partial merging, modifiers, foreign-ABI rules (`C`, `StdCall`, `FastCall`, `SysV64`, `Win64`, `VectorCall`), and `[Export]` validation.
     5. `ExpressionResolutionPass` — expression typing, operator dispatch, eager retroactive literal collapsing, closures, two-phase allocation (`New`/`ManagedNew`).
     6. `VisibilityAnalysisPass` *(parallel)* — `private`/`protected`/`internal`/`public` access enforcement.
     7. `ConstAnalysisPass` — compile-time evaluation and constant propagation.
     8. `ControlFlowAnalysisPass` *(parallel)* — CFG construction, reachability (`MH3004`), return/divergence checks (`MH1010`, `MH1011`), literal defaulting.
     9. `LifetimeAnalysisPass` *(parallel)* — ownership lowering, move/borrow/escape analysis, and drop elaboration with per-worker `OwnershipTypeClassifier`.
     10. `SafetyAnalysisPass` *(parallel)* — `unsafeonly`/`unsafe` boundary checks (`MH2040`), unused local warnings (`MH3005`), and unused parameter / unnecessary init editor hints (`MH4001`, `MH4002`).
5. **Lowering Stage (`src/Maho/Lowering/`)**
   - Stops cleanly under `--check`; otherwise `Lowerer` emits Eisho metadata (`#META`) and unified EIL bytecode (`#IL`) — see [`eisho-metadata.md`](eisho-metadata.md), [`eil-specification.md`](eil-specification.md), and [`lowering.md`](lowering.md).
6. **Diagnostics & Status Output**
   - Four severities: `Error`, `Warning`, `Info`, and `Hint` (LSP severity `4` with `DiagnosticTag.Unnecessary` for faded editor text; omitted from CLI text/pretty output).
   - `miryo` reports `Errors: <e>, Warnings: <w>, Info: <i>` per project and distinguishes `compiler errors in`, `compiler warnings in`, and `compiler info in` headers.

## Reading Strategy

- Debugging visible CLI/LSP behavior: start in [`cli.md`](cli.md) or [`miryo.md`](miryo.md) and walk inward.
- Debugging spans or underlines: read [`source-text.md`](source-text.md) before [`diagnostics.md`](diagnostics.md).
- Changing AST shapes: read [`syntax.md`](syntax.md) and the category guides before touching the parser.
- Adding diagnostics: add the code to `DiagnosticsManager`, update [`diagnostic-codes.md`](diagnostic-codes.md), and verify terminal/LSP severity mapping.
