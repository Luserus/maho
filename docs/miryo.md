# Miryo Build Tool and Project Manager Guide

`Miryo` (compiled as `miryo`) is the build system, project/workspace orchestrator, and toolchain launcher for Maho.

`Miryo` is decoupled from both `Maho` and `MahoServer` (NativeAOT binary does not link `MahoServer`). It parses `.mhpr` / `.mrws` files, computes topological build tiers, delegates compilation to `mahoc` via subprocess + named result pipe, and routes LSP/daemon supervision through `server-manager`.

---

## 1. CLI Commands

| Command | Description |
|---|---|
| `miryo new <bin\|lib\|workspace> [name] [options]` | Scaffolds a new project (`.mhpr`, source template, optional `.gitignore`) or workspace (`.mrws`). |
| `miryo new workspace <name>` | Scaffolds a new `.mrws` workspace. |
| `miryo build [options] [path]` | Builds or checks a `.mhpr` project, `.mrws` workspace, or source directory. |
| `miryo run [build-options] [path] [-- [args...]]` | Builds the target project (quietly with live TTY progress by default) and executes the compiled binary. |
| `miryo test [build-options] [path]` | Runs check-only build for the target. |
| `miryo ls --stdio` | Starts the LSP server via `server-manager lsp --context-cmd`, caching project context from `miryo resolve-context`. |
| `miryo resolve-context <path>` | Resolves project/workspace compilation options as JSON for `server-manager` / LSP caching. |
| `miryo clean [path]` | Removes `target/`, `bin/`, and `obj/` artifacts. |
| `miryo sdk [sub]` | Manages prebuilt Maho frontend (`~/.miryo/maho/`) and independent Eisho runtime (`~/.eisho/`) packages (`install`, `list`, `update`, `uninstall`, `use`, `doctor`, `update-shims`). |
| `miryo config refresh` | Re-downloads `miryo.config` from the hardcoded bootstrap URL (or `--config-url=<url>` / `MIRYO_CONFIG_URL`). |
| `miryo update` | Self-updates `miryo` / `miryo-update` in `~/.miryo/miryo/`. |
| `miryo uninstall [options]` | Removes Miryo and its managed Maho toolchain (`~/.miryo/`), and optionally removes independent Eisho (`~/.eisho/`) with a dependency warning (`--purge-eisho` / `--no-purge-eisho`). |
| `miryo workspace ...` | Workspace inspection/management helpers. |
| `miryo compile <mahoc-args...>` | Forwards raw arguments directly to `mahoc`. |
| `miryo compiler-server shutdown` | Gracefully stops active `maho-server` daemons via `server-manager`. |

### Key `miryo build` Options
All value-taking long options require `--flag=<value>` syntax (short flags like `-p`, `-o`, `-w` remain space-separated):
- `-p <name>`, `--project=<name>`: Build a single project and its transitive dependencies inside a workspace.
- `--profile=<name>`: Apply a named profile from `.mrws` `Profiles`.
- `--debug` / `--release`: Emit native binaries into `bin/v<version>/debug/` (default) or `bin/v<version>/release/`.
- `--all`: Build all workspace members, ignoring `Default`.
- `--exclude=<name>`: Skip matching projects.
- `--check`: Frontend type-check without lowering.
- `--stop-at-il`: Compile up to IL without native linking.
- `--emit-meta`: Emit unified Eisho modules (`.eim`: metadata + binary `#IL`) into `bin/meta/` (or `-o` / `--output=<dir>`).
- `--emit-il`: Emit human-readable EIL text (`.eil`) into `bin/meta/` (or `-o` / `--output=<dir>`).
- `--emit-ll`: Emit LLVM IR (`.ll` + `eirt.ll`) into `bin/meta/` (skipping native link).
- `--timings`: Show aligned per-step Miryo, IPC, syntax, pass, decl-check, and ownership timings plus workspace summary.
- `--verbosity=<none|verbose>` (shorthand `--quiet`/`-q`, `--verbose`): Default `verbose` for `build`, `none` for `run`/`test` (with single-line live TTY `Building (0.0s)` progress).
- `--color[=<auto|always|never>]`: Control ANSI colors.
- `-np`, `--no-project`: Compile a directory directly without `.mhpr`/`.mrws`.
- `-o <dir>`, `--output=<dir>`: Output directory destination.
- `--config=<path>`: Custom `miryo.config`.

---

## 2. Diagnostic Output & Counts

- Per project: `Errors: <e>, Warnings: <w>, Info: <i>`.
- Workspace footer: `errors: <e>, warnings: <w>, info: <i>`.
- Diagnostic headers distinguish `compiler errors in '<path>':`, `compiler warnings in '<path>':`, and `compiler info in '<path>':`.
- `Hint` diagnostics (`MH4001`, `MH4002`) are omitted from CLI output and excluded from `Info` counts; editors receive them faded via LSP (`severity: 4`, `tags: [1]`).
- Relative diagnostic paths are supported via `--diagnostic-paths` / config (avoiding leaking user home paths in build output).

---

## 3. Workspaces (`.mrws`)

Workspaces group `.mhpr` projects and nested `.mrws` workspaces into a topological dependency DAG:

```mrws
Name : "TestStd";

Members : [
    "Core",
    "Meta",
    "Runtime",
    "Macros",
    "Memory",
    "Collections",
    "Text",
    "IO",
    "TestApp"
];

Default : [ "TestApp" ];
```

- **Hierarchical Nesting**: Supports nested `.mrws` files with automatic path rebasing.
- **Cycle Detection**: Reports project and workspace reference cycles.
- **Topological Tiers**: Builds independent projects in earlier tiers before downstream consumers.
- **Non-Transitive Exports by Default**: Project references do not re-export upstream dependencies unless marked with `Export : true`.
- **Failure Short-Circuiting**: Dependent projects are skipped when an upstream tier fails.
- **Shared Settings**: `Shared` configuration (`GlobalAliases`, `GlobalUnsafeEnabled`, `AllowManaged`, etc.) propagates to member projects.

---

## 4. Project Configuration (`.mhpr`)

| Field | Type | Description |
|---|---|---|
| `Version` | string (optional) | Semantic module version emitted into `ModuleDef.ModuleVersionStr`; inherits from enclosing `.mrws` `Version` when omitted. |
| `EntryFile` | string (optional) | Entry-point source file path. |
| `ImplicitTopLevel` | bool | Allows top-level statements on the entry file without `#pragma toplevel enable`. |
| `GlobalUnsafeEnabled` | bool | Enables unsafe operations project-wide (`--global-unsafe`). |
| `AllowManaged` | bool | Enables or forbids GC-managed types/allocations up front (default: `true`; overridden by `#pragma managed`). |
| `TargetOs` / `TargetArch` | string (optional) | Target platform hints forwarded to `mahoc` for future lowering. |
| `ProjectsReferenced` | array of strings / objects | Referenced `.mhpr` projects (`Export` defaults to `false`). |
| `GlobalAliases` | map of string: string | Global aliases forwarded as `--alias <name>=<target>`. |
| `Sources` | object (optional) | Source discovery rules (`Directory`, `SourceFiles`, `ByName`). |

---

## 5. Configuration File (`miryo.config`) & Unified Layout

Toolchain installations are split into two roots so Eisho remains frontend-independent:
- **Unified Miryo/Maho home (`MIRYO_HOME`, default `~/.miryo`)**:
  - `miryo/` — `miryo`, `miryo-update`, `miryo.config`, `manifest.json`
  - `maho/` — `tools/v0.3/`, `compiler/v0.3/`, `server/`
  - `shims/` — unified `PATH` directory containing `miryo`, `miryo-update`, `mahoc`, `maho-server`, and `server-manager`
- **Independent Eisho home (`EISHO_HOME`, default `~/.eisho`)**:
  - `tools/v0.1/` — `eil2llvmir`, `eisho-dump`, `manifest.json`
  - `codec/v0.1/` — `EishoCodec.dll`, `manifest.json`
  - `shims/` — `eil2llvmir`, `eisho-dump`
  - `manifest.json` — active and installed Eisho versions

All packages are downloaded as **prebuilt binaries** via `index.json` (source builds are retired). Only the single bootstrap URL (`https://github.com/Luserus/maho/releases/latest/download/miryo.config`) is hardcoded in `miryo` (overridable via `--config-url=<url>` or `MIRYO_CONFIG_URL`).

Miryo searches for `miryo.config` in `--config=<path>`, `./miryo.config`, then `<miryo-exe-dir>/miryo.config` (`~/.miryo/miryo/miryo.config`). It configures repositories, `toolchain_root`, `eisho_root`, tool search paths (`mahoc`, `mahoc_server`, `mahoc_compiler`, `server_manager`, `eil2llvmir`, `eisho_dump`, `llvm_opt`, `llvm_clang`), and `miryo new` templates.
