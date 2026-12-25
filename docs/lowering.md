# Maho → Eisho → LLVM Lowering Pipeline

This document describes the end-to-end lowering pipeline from resolved Maho ASTs through Eisho metadata + IL (`.eim` / `.eil`) to LLVM IR (`.ll` + `eirt.ll`) and native executables.

---

## 1. Frontend Lowering (`src/Maho/Lowering/`)

Entry point: [Lowerer.cs](../src/Maho/Lowering/Lowerer.cs) (`Lower(Compilation, EishoEmitOptions?)`).

1. **Stage 1 — `MetadataLowerer` (`src/Maho/Lowering/Metadata/MetadataLowerer.cs`)**
   - Emits `ModuleRef`, topological `Namespace` trie (row `0` = global root), `TypeDef`, `FieldDef`, `FuncDef`, property getter/setter `FuncDef`s, `AttrDef`, `ParamDef` (including tuple enum variant payloads), `GenericParamDef`, `VariantDef`, `PropertyDef`, `AliasDef`, `ConstDef`, `GlobalDef`, `ExtensionDef` (with monotonic `FirstMethod`/`FirstProperty`), `BaseClause`, `TraitConformance`, `ConformanceMemberMap`, `GenericConstraint`, `CustomAttribute` (`[module: ...]`), `IntrinsicBinding`, `MemberDispatchInfo`, `ExternImport`, `NamespaceIndex`, and `ModuleDef`.
   - Resolves cross-module intrinsic types (`Tuple`, `Never`, `Bool`, `Int32`, `Float64`, `Str`, `Char`, `NUInt`) via `TypeRef` when not defined in the current module.
   - Provides shared `internal static` helpers: `EncodeType`, `GetOrCreateTypeToken`, `ResolveCallableToken`, `GetOrCreateTypeSpec`, `GetOrCreateMethodSpec`, `GetOrCreateFieldSpec`.
   - `MetadataLoader.cs` reconstructs imported symbols and types from referenced `.eim` modules.

2. **Stage 2 — `IlLowerer` (`src/Maho/Lowering/IL/`)**
   - `IlLowerer.cs`: orchestrates functions, methods, property accessors, and `<ModuleInit>`; emits temporary slots (`%0, %1, ...`) separately from declared source locals (`$0, $1, ...`); records `ExceptionClauseRow`; patches open-generic offsets past `ConcreteIlEnd`; sets `TypeInst` sentinel.
   - `IlLowerer.Places.cs`: `TryLowerPlace` (locals, globals, fields, `deref_ref`/`deref_ptr`, `->` arrow hops, tuple elems, array/slice indices, variadic pack indices, scope resolution), `EmitResolvedCall` (`call` / `call.extern` / `call.virt` / `call.dyn`), literal dispatch, cross-module `MemberRef`.
   - `IlLowerer.Expressions.cs`: `ResolvedTree`-driven operators, short-circuit `&&`/`||`, property/indexer/generic-indexer getters & setters, object/array/variant creation, tuples, collections, `as` / `is` casts & `dyn.make`, `default`, `nameof`, `const { ... }`, `Slice.Length` (`agg.slice_len`), lambdas, `MacroInvocationExpression` (`EI0004`).
   - `IlLowerer.ControlFlow.cs`: `if` / `const if`, `while`, `for` / `const for`, `match` (wildcard, variable, enum variant, literal, type patterns), `try`/`catch`/`finally`, labels/`goto`, `yield` (`EI0003`).
   - `IlLowerer.Ownership.cs`: `OwnershipTypeClassifier` integration (`copy`/`move`/`copy_or_move`), lexical `ScopeFrame` LIFO drops (`drop` / `drop.cond` + `drop_flag.set` / `drop.auto`), `borrow.end`, `var.dead`, and `gc.write_barrier`.
   - `DropUnwindBuilder.cs`: synthesizes `DropUnwind` landing pads ending with `resume`.

---

## 2. Backend Lowering (`src/Eil2LlvmIr/`)

`eil2llvmir` converts one or more unified `.eim` modules into target-specific LLVM IR (`.ll`) plus the companion minimal runtime module (`eirt.ll`). It does **not** invoke `clang`/`lld` itself; `miryo` runs the native link step.

- **`Graph/ModuleGraph.cs`**: loads root and referenced `.eim` modules, indexes definitions, and resolves cross-module `TypeRef` / `MemberRef` tokens.
- **`Mono/GenericEnv.cs` & `Mono/MonomorphizerEngine.cs`**: substitutes generic type/const arguments across open-generic bodies, demand-driven monomorphization of specialized types/functions/fields/globals, and enforces recursion limits (`EI1008`).
- **`Layout/TargetLayoutEngine.cs`**: computes target-specific struct/enum/union/tuple/fat-pointer sizes, alignments, strides, and field byte offsets.
- **`Emit/LlvmVTableEmitter.cs`**: emits `TypeInfo` descriptors, trait tables, vtables (`[type_info, drop_fn, data_offset, slot[0..]]`), and RTTI cast helpers for `is` / `as` / `call.dyn`.
- **`Emit/LlvmRuntimeEmitter.cs`**: emits `eirt.ll` (`@main` → `<ModuleInit>` → user `Main`, exit, abort, and minimal runtime helpers with no C shim).
- **`Emit/LlvmModuleEmitter.cs`**: emits target datalayout/triple, named struct types, globals, string literals, extern declarations, vtables, and lowers all concrete/specialized functions.
- **`Emit/LlvmFunctionEmitter.cs`**: lowers EIL basic blocks, mutable places, temporaries (`%tN`), calls, control flow, aggregates, casts, and drops to LLVM IR using `LlvmIrBuilder.cs`.
- **`Intrinsics/LlvmIntrinsicLowerer.cs`**: lowers `IntrinsicBinding` ALU, bitwise, comparison, numeric conversion, and OS/libc syscall calls directly to LLVM IR instructions or target calls.
- **`Emit/LlvmIrVerifier.cs`**: validates emitted LLVM IR structure before writing `.ll` outputs (`EI1009`).
- **`Target/TargetSpec.cs` & `Target/NameUtils.cs`**: target triple parsing, syscall ABI selection, and LLVM symbol sanitization/mangling.

---

## 3. Top-Level Statements & `ModuleInit`

When a file enables `#pragma toplevel enable`, `SymbolDiscoveryPass` synthesizes a `<ModuleInit>` function with `SpecialFunctionKind.ModuleInit`.
- If no explicit `Main` exists, `ModuleDef.EntryPointFunc` points to `<ModuleInit>`.
- If both exist, `IlLowerer` calls `<ModuleInit>` at the entry of `Main`.
- `<ModuleInit>` runs non-const dynamic global initializers first, then top-level statements in source order.

---

## 4. Eisho Diagnostics (`EIxxxx`)

Unified prefix across the Eisho toolchain (`EI0xxx` lowerer, `EI1xxx` `eil2llvmir`, `EI2xxx` codec/dump reserved, `EI3xxx` runtime reserved).

Maho lowerer diagnostics (`EI0xxx`), defined in [DiagnosticsManager.Lowering.cs](../src/Maho/Diagnostics/DiagnosticsManager.Lowering.cs):

| Code | Severity | Meaning |
| --- | --- | --- |
| `EI0001` | Error | Unlowered/unsupported expression kind in `IlLowerer` |
| `EI0002` | Error | Unlowered/unsupported statement kind in `IlLowerer` |
| `EI0003` | Error | Deferred `yield` / generator statement |
| `EI0004` | Error | Unexpanded macro invocation reached lowering |
| `EI0005` | Error | Missing resolved symbol/metadata token during lowering |
| `EI0006` | Warning | Lossy or incomplete metadata emitted during lowering |

`eil2llvmir` backend diagnostics (`EI1xxx`), defined in [Eil2LlvmIrDiagnostic.cs](../src/Eil2LlvmIr/Diagnostics/Eil2LlvmIrDiagnostic.cs):

| Code | Severity | Meaning |
| --- | --- | --- |
| `EI1001` | Error | Input file / container error |
| `EI1002` | Error | Missing referenced module (`.eim`) |
| `EI1003` | Error | Invalid target triple or CLI option |
| `EI1004` | Warning/Error | Unresolved metadata token |
| `EI1005` | Error | Unsupported EIL opcode |
| `EI1006` | Error | Unsupported syscall for target |
| `EI1007` | Error | GC operation encountered with `--gc=none` |
| `EI1008` | Error | Monomorphization recursion depth exceeded |
| `EI1009` | Error | LLVM IR verification failed |
| `EI1010` | Error | Deferred dynamic feature |
| `EI1011` | Error | Exception handling mode unsupported |

*(Stdlib iterators such as `SliceIterator<T, D>` and `Array<T, N, D>` are ordinary structs implementing `Iterator<T>` / `Iterable<T, TIterator>` and do not use `yield`.)*

---

## 5. Emitting & Inspecting Artifacts

CLI / `miryo` flags (all value-taking long options use `--flag=<value>`):
- `--emit-meta` → unified `.eim` container (metadata + binary `#IL`)
- `--emit-il` → human-readable `.eil` IL text
- `--emit-ll` → LLVM IR (`.ll` + `eirt.ll`), skipping native link

Inspect and verify output:
```bash
bin/shims/miryo build Samples/TestStd --emit-meta -o ./out
bin/shims/miryo build Samples/TestStd --emit-il -o ./out
bin/eisho/shims/eisho-dump ./out/Std.Core.eim --il --verify
bin/eisho/shims/eil2llvmir ./out/TestApp.eim -L ./out -o ./ll-out
```
