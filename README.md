# Maho

The compiler, language server, and toolchain for the Maho programming language.

[![.NET](https://github.com/Luserus/maho/actions/workflows/dotnet.yml/badge.svg?branch=develop)](https://github.com/Luserus/maho/actions/workflows/dotnet.yml)

Maho is a systems-first language with an unmanaged default model, zero-cost borrow/lifetime checking, hygienic syntactic and procedural macros, traits, and an opt-in managed runtime (`class`, `managed struct`/`enum`/`union`/`trait`). The frontend is complete through static semantic analysis, safety/visibility checks, incremental body re-resolution, and LSP tooling; backend lowering and native code generation (MIL → LLVM IR) are next.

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
└── maho/                      # Compiler toolchain & daemon
    ├── tools/<version>/       # mahoc, maho-server, manifest.json
    ├── compiler/<version>/    # Maho.dll & manifest.json
    ├── server/                # server-manager (daemon & LSP launcher)
    └── shims/                 # PATH-friendly shims (mahoc, maho-server, maho-ls)
```

---

## Installing & Managing the Toolchain

Download a single `miryo` release binary for your platform, then initialize Miryo and install the Maho SDK (requiring the .NET 11 SDK when building components from source):

```bash
# 1. Initialize Miryo (optionally moves miryo* -> ~/.miryo/miryo, fetches miryo.config,
#    installs miryo-update + manifest.json, and optionally updates MIRYO_HOME/PATH).
#    Running any command other than help/version/uninstall without miryo.config also prompts to initialize.
./miryo init

# 2. Install the Maho SDK (prompts for bundle, install directory [default: ~/.maho], and MAHO_HOME/PATH)
miryo sdk install

# Update Miryo or installed SDK versions
miryo update
miryo sdk update all --version-all

# Refresh miryo.config and check for newer releases
miryo config refresh

# 3. Uninstall the Maho SDK (active version, all versions, or full .maho + MAHO_HOME cleanup)
miryo sdk uninstall all
miryo sdk uninstall all --version-all
miryo sdk uninstall all --cleanup

# 4. Uninstall Miryo (prompts to clean MIRYO_HOME, purge .maho, and clean MAHO_HOME,
#    with a final confirmation before purging everything)
miryo uninstall

# Non-interactive full removal
miryo uninstall --purge-sdk --remove-path -y
```

---

## Quick Start

### With `miryo` (projects & workspaces)
```bash
# Scaffold a project or workspace
./bin/miryo/miryo new bin MyApp
./bin/miryo/miryo new lib MyLib
./bin/miryo/miryo new workspace MyWorkspace

# Type-check a project or workspace (e.g., the sample standard library)
./bin/miryo/miryo build --check Samples/TestStd/TestStd.mrws

# Type-check with detailed per-stage timings
./bin/miryo/miryo build --check --timings Samples/TestStd/TestStd.mrws

# Launch the stdio LSP server
./bin/miryo/miryo ls --stdio

# Stop background compiler servers
./bin/miryo/miryo compiler-server shutdown
```

### With `mahoc` (direct compiler driver)
```bash
# Type-check a file or directory
./bin/maho/shims/mahoc --check src/Program.mh
./bin/maho/shims/mahoc --check src/

# Profile compilation passes
./bin/maho/shims/mahoc --check --profile src/

# Emit JSON diagnostics
./bin/maho/shims/mahoc --diagnostics json -o - src/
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
- [`docs/lifetime-analysis.md`](docs/lifetime-analysis.md) — Ownership IR, implicit Copy/Move, borrow checking, escape analysis, and drop elaboration.
- [`docs/source-text.md`](docs/source-text.md) — UTF-8 text representation, line indexing, and span math.
- [`docs/syntax.md`](docs/syntax.md) — Syntax tree architecture, zero-reflection child visitors, and AST category guides:
  - [`docs/syntax-declarations.md`](docs/syntax-declarations.md)
  - [`docs/syntax-expressions.md`](docs/syntax-expressions.md)
  - [`docs/syntax-fragments.md`](docs/syntax-fragments.md)
  - [`docs/syntax-statements.md`](docs/syntax-statements.md)
