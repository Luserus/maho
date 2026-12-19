# Source Tree Guide

The repository is organized into seven focused projects under `src/` plus the test suite under `tests/`:

## Core Projects (`src/`)

- [`compiler-library.md`](compiler-library.md) (`src/Maho`): the reusable core compiler library (`net11.0`) containing `SourceText`, lexer, parser, zero-reflection `SyntaxSpan` child visitors, AST hierarchy, `DiagnosticsManager`, `CompilationPhaseTimers`, metadata scaffolding (`Metadata/`), macro expansion, incremental body re-resolution (`Resolution/Incremental/`), and the 10-pass semantic resolver.
- `src/MahoServer`: shared compiler-server protocol (`CompilerServerProtocol`), package discovery, client IPC transport, LSP stdio host (`LspStdioHost`), and session/context caching.
- `src/MahoServerHost`: background compiler daemon (`maho-server`) communicating over named pipes / domain sockets for warm compilation caching.
- `src/MahoServerManager`: daemon lifecycle and LSP supervisor (`server-manager`), decoupled from `Miryo`'s NativeAOT binary (`shutdown`, `lsp --context-cmd`, `query`).
- [`miryo.md`](miryo.md) (`src/Miryo`): the project manager and build tool CLI (`miryo`), containing `Miryo.Build` for `.mhpr` project and `.mrws` workspace parsing, topological dependency scheduling, `resolve-context` JSON bridge, toolchain lookup, and subprocess orchestration.
- [`cli.md`](cli.md) (`src/MahoCli`): the executable compiler driver (`mahoc`), profiling output, and ANSI terminal diagnostic renderer (`TerminalDiagnosticRenderer`).
- `src/MiryoUpdate`: toolchain update utility (`miryo-update`).

## Tests & Samples

- `tests/Maho.Tests`: xUnit test suite (**1,255** automated tests) organized into `Syntax/`, `Semantics/`, `Types/`, `Intrinsics/`, `Macros/`, `Diagnostics/`, and `Tooling/` (including `FinalFrontendFeaturesTests`, `IncrementalBodyResolutionTests`, and `ProjectReferencesAndMetadataTests`).
- `Samples/TestStd`: multi-project sample workspace (`TestStd.mrws`) exercising `Std.Core`, `Std.Meta`, `Std.Runtime`, `Std.Macros`, `Std.Memory`, `Std.Collections`, `Std.Text`, `Std.IO`, and `TestApp`.

## Distribution & Build Scripts

- `bin/`: compiled toolchain output split into `bin/maho/` (`tools/<version>/`, `compiler/<version>/`, `server/`, `shims/`) and `bin/miryo/`.
- `build-maho`: cross-platform Bash build script (`-s` for NativeAOT, `-d` for Debug, `--all` for multi-platform).
- `build-maho.ps1`: PowerShell build script for Windows and PowerShell Core.
- `build-maho.cmd`: Windows Command Prompt launcher.

## Suggested Reading Order

1. [`README.md`](../README.md) — build/run overview and documentation map
2. [`repository-guide.md`](repository-guide.md) — subsystem map and pipeline overview
3. [`miryo.md`](miryo.md) & [`cli.md`](cli.md) — tooling and driver workflows
4. [`compiler-library.md`](compiler-library.md) — 10-pass semantic resolver, parallelism, and incremental resolution
5. [`language-theory.md`](language-theory.md) — formal grammar, precedence, and resolution semantics
6. Subsystem deep dives: [`source-text.md`](source-text.md), [`syntax.md`](syntax.md), [`lifetime-analysis.md`](lifetime-analysis.md), [`diagnostics.md`](diagnostics.md), [`diagnostic-codes.md`](diagnostic-codes.md), [`analysis.md`](analysis.md)
