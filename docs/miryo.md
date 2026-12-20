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
| `miryo run [build-options] [path] [-- [args...]]` | Builds the target project and invokes execution (currently reports lowering/execution not yet implemented). |
| `miryo test [build-options] [path]` | Runs check-only build for the target. |
| `miryo ls --stdio` | Starts the LSP server via `server-manager lsp --context-cmd`, caching project context from `miryo resolve-context`. |
| `miryo resolve-context <path>` | Resolves project/workspace compilation options as JSON for `server-manager` / LSP caching. |
| `miryo clean [path]` | Removes `target/`, `bin/`, and `obj/` artifacts. |
| `miryo sdk [sub]` | Interactive Maho SDK manager (`install`, `list`, `update`, `uninstall`, `use`, `doctor`, `update-shims`). |
| `miryo config refresh` | Re-downloads `miryo.config` from the hardcoded bootstrap URL (or `--config-url` / `MIRYO_CONFIG_URL`). |
| `miryo update` | Self-updates `miryo` / `miryo-update` in Miryo's own install directory. |
| `miryo workspace ...` | Workspace inspection/management helpers. |
| `miryo compile <mahoc-args...>` | Forwards raw arguments directly to `mahoc`. |
| `miryo compiler-server shutdown` | Gracefully stops active `maho-server` daemons via `server-manager`. |

### Key `miryo build` Options
- `-p`, `--project <name>`: Build a single project and its transitive dependencies inside a workspace.
- `--all`: Build all workspace members, ignoring `Default`.
- `--exclude <name>`: Skip matching projects.
- `--check`: Frontend type-check without lowering.
- `--stop-at-il` / `--emit-il`: Request `.mil` emission.
- `--timings` / `--timing` / `--profile`: Show aligned per-step Miryo, IPC, syntax, pass, decl-check, and ownership timings plus workspace summary.
- `--color <auto|always|never>`: Control ANSI colors.
- `-np`, `--no-project`: Compile a directory directly without `.mhpr`/`.mrws`.
- `-o`, `--output <dir>`: Output directory (defaults to `target/`).
- `--config <path>`: Custom `miryo.config`.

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
| `EntryFile` | string (optional) | Entry-point source file path. |
| `ImplicitTopLevel` | bool | Allows top-level statements on the entry file without `#pragma toplevel enable`. |
| `GlobalUnsafeEnabled` | bool | Enables unsafe operations project-wide (`--global-unsafe`). |
| `AllowManaged` | bool | Enables or forbids GC-managed types/allocations up front (default: `true`; overridden by `#pragma managed`). |
| `TargetOs` / `TargetArch` | string (optional) | Target platform hints forwarded to `mahoc` for future lowering. |
| `ProjectsReferenced` | array of strings / objects | Referenced `.mhpr` projects (`Export` defaults to `false`). |
| `GlobalAliases` | map of string: string | Global aliases forwarded as `--alias <name>=<target>`. |
| `Sources` | object (optional) | Source discovery rules (`Directory`, `SourceFiles`, `ByName`). |

---

## 5. Configuration File (`miryo.config`) & Separated SDK Bootstrap

Miryo and the Maho SDK are **completely separated**:
- **Miryo directory (`MIRYO_HOME`)**: wherever the single-file `miryo` executable lives (contains `miryo`, `miryo.config`, and `miryo-update`).
- **Maho SDK directory (`MAHO_HOME`)**: any arbitrary directory chosen during `miryo sdk install` (contains `tools/<version>/`, `compiler/<version>/`, `server/`, `shims/`).
- Only a single bootstrap URL (`https://github.com/Luserus/maho/releases/latest/download/miryo.config`) is hardcoded in `miryo` (overridable via `--config-url` or `MIRYO_CONFIG_URL`). Running **`miryo sdk install`** with no flags automatically downloads `miryo.config` if missing, prompts for the SDK directory, installs the `sdk` bundle from `toolchain.build.json` / `index.json`, persists `toolchain_root` in `miryo.config`, and asks two separate prompts to add `MIRYO_HOME` + `<miryo-dir>` and `MAHO_HOME` + `<sdk-dir>/shims` to `PATH`.

Miryo searches for `miryo.config` in `--config <path>`, `./miryo.config`, then `<miryo-dir>/miryo.config`. It configures repositories, `toolchain_root`, tool search paths (`mahoc`, `maho_server`, `mahoc_compiler`, `server_manager`, future LLVM tools), and `miryo new` templates.
