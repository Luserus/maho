# Source Tree Guide

The repository is organized into ten focused projects under `src/` plus test suites under `tests/`:

## Core Projects (`src/`)

- [`compiler-library.md`](compiler-library.md) (`src/Maho`): reusable core compiler library (`net11.0`) containing `SourceText`, lexer, parser, zero-reflection `SyntaxSpan` child visitors, AST hierarchy, `DiagnosticsManager`, `CompilationPhaseTimers`, metadata scaffolding (`Metadata/`), macro expansion, incremental body re-resolution (`Resolution/Incremental/`), the 10-pass semantic resolver, and Eisho lowering (`Lowering/`).
- [`eisho-metadata.md`](eisho-metadata.md) (`src/EishoCodec`): independent binary codec for unified Eisho modules (`.eim`), metadata tables/heaps, EIL bytecode (`IL/`), verification (`EilVerifier`), and human-readable IL formatting (`EilTextFormatter`).
- `src/EishoDump`: CLI inspection and verification tool (`eisho-dump`) for `.eim`, `.eiext`, `.eipdb`, and native embedded Eisho sections.
- [`lowering.md`](lowering.md) (`src/Eil2LlvmIr`): backend lowerer (`eil2llvmir`) converting `.eim` modules into target-specific LLVM IR (`.ll`) and the minimal runtime module (`eirt.ll`) with monomorphization, vtables/RTTI, target layout, and intrinsic/syscall lowering.
- `src/MahoServer`: shared compiler-server protocol (`CompilerServerProtocol`), package discovery, client IPC transport, LSP stdio host (`LspStdioHost`), and session/context caching.
- `src/MahoServerHost`: background compiler daemon (`maho-server`) communicating over named pipes / domain sockets for warm compilation caching.
- `src/MahoServerManager`: daemon lifecycle and LSP supervisor (`server-manager`), decoupled from `Miryo`'s NativeAOT binary (`shutdown`, `lsp --context-cmd`, `query`).
- [`miryo.md`](miryo.md) (`src/Miryo`): project manager, prebuilt toolchain installer, build tool CLI (`miryo`), and native link orchestrator (`Miryo.Build/MiryoNativeLinker.cs`).
- [`cli.md`](cli.md) (`src/MahoCli`): executable compiler driver (`mahoc`), profiling output, and ANSI terminal diagnostic renderer (`TerminalDiagnosticRenderer`).
- `src/MiryoUpdate`: toolchain self-update utility (`miryo-update`).

## Tests & Samples

- `tests/Maho.Tests`: xUnit test suite covering syntax, semantics, types, intrinsics, macros, diagnostics, lowering, tooling, and LSP behavior.
- `tests/EishoCodec.Tests`: unit tests for Eisho container format, metadata tables/heaps, token/mask helpers, EIL encoding/decoding, and verification.
- `tests/Eil2LlvmIr.Tests`: unit tests for `eil2llvmir` generic specialization, target layouts, intrinsics, vtables/RTTI, and LLVM IR emission.
- `Samples/TestStd`: multi-project standard library workspace (`TestStd.mrws`) with projects under `src/`: `Core`, `Meta`, `Runtime` (and nested `Runtime/Platform`), `Memory`, `Collections`, `Text`, and `IO`.
- `Samples/TestApp`: standalone sample executable project referencing the `Samples/TestStd` library projects.

## Distribution & Build Scripts

- `bin/`: compiled toolchain output mirroring the installed layout:
  - `bin/miryo/` (`miryo`, `miryo-update`, `miryo.config`, `manifest.json`)
  - `bin/maho/` (`tools/v0.3/`, `compiler/v0.3/`, `server/`)
  - `bin/shims/` (unified shims: `miryo`, `miryo-update`, `mahoc`, `maho-server`, `server-manager`)
  - `bin/eisho/` (`tools/v0.1/`, `codec/v0.1/`, `shims/`, `manifest.json`)
- `build-maho`: cross-platform Bash build script (`-s` for NativeAOT, `-d` for Debug, `--all` for multi-platform, `--install` for `~/.miryo/` + `~/.eisho/`).
- `build-maho.ps1`: PowerShell build script for Windows and PowerShell Core.
- `build-maho.cmd`: Windows Command Prompt launcher.

## Suggested Reading Order

1. [`README.md`](../README.md) — build/run overview and documentation map
2. [`repository-guide.md`](repository-guide.md) — subsystem map and pipeline overview
3. [`miryo.md`](miryo.md) & [`cli.md`](cli.md) — tooling and driver workflows
4. [`compiler-library.md`](compiler-library.md) — 10-pass semantic resolver, parallelism, and incremental resolution
5. [`lowering.md`](lowering.md), [`eisho-metadata.md`](eisho-metadata.md), & [`eil-specification.md`](eil-specification.md) — Eisho lowering, metadata schema, EIL bytecode, and `eil2llvmir`
6. [`language-theory.md`](language-theory.md) — formal grammar, precedence, and resolution semantics
7. Subsystem deep dives: [`source-text.md`](source-text.md), [`syntax.md`](syntax.md), [`lifetime-analysis.md`](lifetime-analysis.md), [`diagnostics.md`](diagnostics.md), [`diagnostic-codes.md`](diagnostic-codes.md), [`analysis.md`](analysis.md)
