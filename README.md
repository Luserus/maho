# Maho

The compiler, language server, and toolchain for the Maho programming language.

[![.NET](https://github.com/Luserus/maho/actions/workflows/dotnet.yml/badge.svg?branch=develop)](https://github.com/Luserus/maho/actions/workflows/dotnet.yml)

Maho is a systems-first language with an unmanaged default model, zero-cost borrow/lifetime checking, hygienic syntactic and procedural macros, traits, and an opt-in managed runtime (`class`, `managed struct`/`enum`/`union`/`trait`). The compiler lowers resolved Maho code to unified Eisho modules (`.eim`: metadata + binary `#IL`), and `eil2llvmir` lowers Eisho modules to LLVM IR (`.ll` + `eirt.ll`) for native linking via `clang`.

---

## Building & Testing

### Prerequisites
- **.NET 11 SDK** (`net11.0`).

### Run Tests & Build Solution
```bash
dotnet test
dotnet build maho.sln
```

The xUnit suite in [`tests/Maho.Tests`](tests/Maho.Tests/) contains **1,255** automated tests covering syntax, macros, intrinsics, types, semantics, lifetimes, diagnostics, incremental resolution, tooling, and LSP behavior.

### Build Standalone Toolchain Binaries
Use the repository build scripts to publish `miryo`, `mahoc`, `maho-server`, `server-manager`, and `miryo-update` into `bin/`:

```bash
# Linux / macOS / WSL
./build-maho

# Windows PowerShell
.\build-maho.ps1

# Windows Command Prompt
build-maho
```

Build script flags:
- Default: Release build into `bin/`.
- `-s` / `--single-file`: Self-contained NativeAOT executables (fast startup, no JIT overhead).
- `-d` / `--debug`: Debug build with `.pdb` symbols and `.deps.json`.
- `--all`: Cross-platform release builds (`linux-x64`, `linux-arm64`, `win-x64`, `osx-x64`, `osx-arm64`).

### Toolchain Output Layout (`bin/`)
```text
bin/
├── miryo/                     # Project/workspace manager & build orchestrator
│   ├── miryo                  # CLI host executable
│   ├── miryo-update           # Toolchain updater
│   ├── miryo.config           # Tool search paths & project templates
│   └── manifest.json
├── maho/                      # Compiler frontend & daemon (v0.3)
│   ├── tools/v0.3/            # mahoc, maho-server, manifest.json
│   ├── compiler/v0.3/         # Maho.dll, EishoCodec.dll & manifest.json
│   └── server/                # server-manager, MahoServer.dll & manifest.json
├── shims/                     # Unified PATH shims (miryo, miryo-update, mahoc, maho-server, server-manager)
└── eisho/                     # Independent Eisho runtime tools (v0.1)
    ├── tools/v0.1/            # eil2llvmir, eisho-dump, manifest.json
    ├── codec/v0.1/            # EishoCodec.dll & manifest.json
    ├── shims/                 # Eisho PATH shims (eil2llvmir, eisho-dump)
    └── manifest.json
```

---

## Installing & Managing the Toolchain

Download a single prebuilt `miryo` release binary for your platform, initialize Miryo, and install the prebuilt Maho frontend + Eisho runtime packages (no .NET SDK required):

```bash
# 1. Initialize Miryo (optionally moves miryo* -> ~/.miryo/miryo/, fetches miryo.config,
#    installs miryo-update + manifest.json, writes unified shims in ~/.miryo/shims/,
#    and optionally updates MIRYO_HOME/PATH).
./miryo init

# 2. Install the Maho frontend (~/.miryo/maho/) and Eisho runtime (~/.eisho/)
miryo sdk install

# Install components independently if desired
miryo sdk install frontend
miryo sdk install eisho

# Update Miryo or installed SDK versions
miryo update
miryo sdk update all --version-all

# Refresh miryo.config and check for newer releases
miryo config refresh

# 3. Uninstall Miryo and its managed Maho toolchain (~/.miryo/)
#    Prompts separately (with a warning) before removing independent ~/.eisho/
miryo uninstall

# Non-interactive full removal including Eisho
miryo uninstall --purge-eisho --remove-path -y
```

---

## Quick Start

### With `miryo` (projects & workspaces)
```bash
# Scaffold a project or workspace
./bin/shims/miryo new bin MyApp
./bin/shims/miryo new lib MyLib
./bin/shims/miryo new workspace MyWorkspace

# Build and run the standalone sample application
./bin/shims/miryo run Samples/TestApp

# Type-check a workspace (e.g., the sample standard library)
./bin/shims/miryo build --check Samples/TestStd/TestStd.mrws

# Type-check with detailed per-stage timings
./bin/shims/miryo build --check --timings Samples/TestStd/TestStd.mrws

# Emit unified Eisho modules (.eim) or human-readable IL (.eil)
./bin/shims/miryo build Samples/TestStd --emit-meta -o ./out
./bin/shims/miryo build Samples/TestStd --emit-il -o ./out

# Launch the stdio LSP server
./bin/shims/miryo ls --stdio

# Stop background compiler servers
./bin/shims/miryo compiler-server shutdown
```

### With `mahoc` (direct compiler driver)
```bash
# Type-check a file or directory
./bin/shims/mahoc --check src/Program.mh
./bin/shims/mahoc --check src/

# Profile compilation passes
./bin/shims/mahoc --check --profile src/

# Emit JSON diagnostics
./bin/shims/mahoc --diagnostics=json -o - src/
```

For full CLI flags, `.mhpr` project files, and `.mrws` workspace configuration, see [`docs/miryo.md`](docs/miryo.md) and [`docs/cli.md`](docs/cli.md).

---

## Where to Find Guides & Language Documentation

### Repository & Tooling Guides
- [`docs/repository-guide.md`](docs/repository-guide.md) — Subsystem map, end-to-end pipeline overview, and reading order.
- [`docs/source-tree.md`](docs/source-tree.md) — Project-by-project layout under `src/`, `tests/`, and `bin/`.
- [`docs/miryo.md`](docs/miryo.md) — `miryo` commands, `.mhpr` projects, `.mrws` workspaces, project references, and `miryo.config`.
- [`docs/cli.md`](docs/cli.md) — `mahoc` flags, profiling, diagnostic routing, and terminal rendering.
- [`docs/analysis.md`](docs/analysis.md) — Public `Maho` analysis APIs, `CompilationOptions`, phase timers, and JSON contracts.
- [`docs/diagnostics.md`](docs/diagnostics.md) — Diagnostic engine, severity levels (`Error`, `Warning`, `Info`, `Hint`), and renderer architecture.
- [`docs/diagnostic-codes.md`](docs/diagnostic-codes.md) — Complete registry of compiler diagnostic codes (`MH0xxx`–`MH9xxx`).

### Language Features & Compiler Internals
- [`docs/language-theory.md`](docs/language-theory.md) — Language grammar, precedence table, types, traits, generics, managed/unmanaged rules, and resolution semantics.
- [`docs/compiler-library.md`](docs/compiler-library.md) — Core `Maho` architecture, all 10 semantic resolution passes, parallel execution, and incremental body re-resolution.
- [`docs/lowering.md`](docs/lowering.md) — Maho → Eisho → LLVM lowering pipeline, `eil2llvmir` architecture, and `EIxxxx` diagnostics.
- [`docs/eisho-metadata.md`](docs/eisho-metadata.md) — Normative Eisho binary metadata schema (`.eim`), tables, heaps, and `eisho-dump`.
- [`docs/eil-specification.md`](docs/eil-specification.md) — EIL v1.0 bytecode specification, opcodes, intrinsics, mangling, and verifier rules.
- [`docs/lifetime-analysis.md`](docs/lifetime-analysis.md) — Ownership IR, implicit Copy/Move, borrow checking, escape analysis, and drop elaboration.
- [`docs/source-text.md`](docs/source-text.md) — UTF-8 text representation, line indexing, and span math.
- [`docs/syntax.md`](docs/syntax.md) — Syntax tree architecture, zero-reflection child visitors, and AST category guides:
  - [`docs/syntax-declarations.md`](docs/syntax-declarations.md)
  - [`docs/syntax-expressions.md`](docs/syntax-expressions.md)
  - [`docs/syntax-fragments.md`](docs/syntax-fragments.md)
  - [`docs/syntax-statements.md`](docs/syntax-statements.md)
