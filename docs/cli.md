# CLI Architecture and Driver Guide

`MahoCli` (compiled as `mahoc`) is the command-line compiler driver and diagnostic renderer. It accepts `.mh` source files and directories directly with zero `.mhpr` project-file awareness, delegates analysis to the persistent `maho-server` daemon (or in-process fallback), and emits formatted diagnostics, JSON, or profiling reports.

For `.mhpr` projects and `.mrws` workspaces, see [`miryo.md`](miryo.md).

---

## 1. Building the Toolchain

```bash
# Linux / macOS / WSL
./build-maho

# Windows PowerShell
.\build-maho.ps1

# Windows Command Prompt
build-maho
```

Flags:
- Default: Release build into `bin/` (`miryo/`, `maho/`, `shims/`, and `eisho/`).
- `-s` / `--single-file`: Self-contained NativeAOT executables.
- `-d` / `--debug`: Debug build with `.pdb` symbols and `.deps.json`.
- `--all`: Cross-platform builds (`linux-x64`, `linux-arm64`, `win-x64`, `osx-x64`, `osx-arm64`).
- `--install` / `-i`: Install into `~/.miryo/` and `~/.eisho/`.

---

## 2. Running `mahoc`

```bash
./bin/shims/mahoc [options] [source-paths...]
# or versioned directly:
./bin/maho/tools/v0.3/mahoc [options] [source-paths...]
```

`source-paths` may be a single `.mh` file, multiple files, or directories (recursive by default; pass `--no-recurse` for shallow scan). When omitted, `mahoc` scans the current working directory.

---

## 3. Command-Line Options

All value-taking long options require `--flag=<value>` syntax (short flags like `-o` remain space-separated).

| Option | Values / Format | Description |
|---|---|---|
| `--check` | Flag | Runs full frontend analysis without lowering or code generation. |
| `--emit-meta` | Flag | Emits unified Eisho module (`.eim`: metadata + binary `#IL`). |
| `--emit-il` | Flag | Emits human-readable EIL text (`.eil`). |
| `--profile` | Flag | Records and emits per-stage I/O, lex, parse, IPC, pass, decl-check, and ownership timings. |
| `--verbosity=<lvl>` | `none`, `verbose` | Output verbosity (shows live TTY `Compiling (0.0s)` progress when appropriate). |
| `--entry` | `<file>` | Explicit entry-point source file. |
| `--no-recurse` | Flag | Do not recurse into subdirectories when scanning directories. |
| `--pattern` | `<glob>` | Source file glob pattern (default: `*.mh`). |
| `--alias`, `--global-alias` | `<alias>=<target>` | Compilation-wide global type alias. |
| `--global-unsafe` / `--unsafe` | Flag / bool | Enables unsafe operations globally. |
| `--allow-managed` | `true`, `false` | Controls whether GC-managed types/boxing/instantiations are permitted (default: `true`). |
| `--implicit-toplevel` | `true`, `false` | Allows top-level statements on the entry file without `#pragma toplevel enable`. |
| `--project-name` | `<name>` | Optional project name metadata. |
| `--module-name` | `<name>` | Optional module name metadata. |
| `--project-directory` | `<path>` | Optional project root directory for relative path formatting. |
| `--reference-project` | `<spec>` | Upstream project compilation key reference. |
| `--reference-compilation` | `<spec>` | Upstream compiled module reference. |
| `--reference-protocol` | `<path>` | Binary metadata protocol input (scaffolding for compiled symbol tables). |
| `--reference` | `<spec>` | Generic module/metadata reference. |
| `--define` | `<SYMBOL>` | Conditional compilation symbol definition. |
| `--output-type` | `<kind>` | Output kind hint (`exe`, `lib`, etc.). |
| `--optimization` | `<level>` | Optimization level hint. |
| `--target-os` | `<os>` | Platform target OS hint for future lowering. |
| `--target-arch` | `<arch>` | Platform target architecture hint for future lowering. |
| `--source-paths-stdin` | Flag | Reads newline-delimited source paths from `stdin`. |
| `--result-pipe` | `<pipe-name>` | Writes JSON `PipeAnalysisSummary` (including `errorCount`, `warningCount`, `infoCount`, `profile`) to a named pipe for `miryo`. |
| `--diagnostics` | `pretty`, `text`, `json` | Diagnostic formatting mode (default: `pretty`). |
| `-np`, `--no-pretty` | Flag | Shortcut to disable pretty styling and colors. |
| `-o`, `--output` | `<file\|->` | Output target path (`-` selects `stderr`). |
| `--color` | `auto`, `always`, `never` | ANSI color control. |
| `--diagnostic-paths` | `relative`, `project`, `full` | Path display mode for diagnostics. |
| `-Werror`, `--warnings-as-errors` | Flag | Promotes warnings to errors. |
| `--compiler-package` | `<path>` | Compiler package directory or `compiler.json`. |
| `--server-path` | `<path>` | Explicit `maho-server` executable path. |
| `--watch` / `--watch-path` | `<path>` | Additional watch paths forwarded to the daemon. |
| `--shutdown-servers` | Flag | Stops active background compiler daemons and exits. |
| `-v`, `--version` | Flag | Prints version and exits. |
| `-h`, `--help` | Flag | Prints usage and exits. |

---

## 4. Diagnostic Rendering & Hint Handling

`TerminalDiagnosticRenderer` emits Rust-style diagnostics with gutters, primary carets (`^^^^`), secondary labels (`----`), notes, help messages, and macro tracebacks.

- **Text & Pretty modes**: `Error`, `Warning`, and `Info` diagnostics are rendered. **`Hint` diagnostics (`MH4001`, `MH4002`) are intentionally omitted** so terminal builds stay clean while editors still receive faded hints via LSP.
- **JSON mode (`--diagnostics json`)**: All severities including `"hint"` are included.
- **Result pipe (`--result-pipe`)**: Reports `errorCount`, `warningCount`, and `infoCount` (`Hint` is excluded from `infoCount`).

### Exit Behavior
- Success (`--check` with no errors): exits `0` silently.
- Failure: writes diagnostics to `stderr`, prints `compilation failed due to <n> error(s)`, and exits `1`.
- Non-`--check` builds without lowering implemented emit `MH9000` at the lowering boundary.
