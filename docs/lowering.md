# Maho → Eisho Lowering Pipeline

This document describes the post-resolution lowering stage in `src/Maho/Lowering/` that converts a resolved Maho compilation directly into Eisho metadata (`#META`) and EIL bytecode (`#IL`) without an intermediate IPC serialization hop.

---

## 1. Pipeline Stages (`Lowerer`)

Entry point: [Lowerer.cs](../src/Maho/Lowering/Lowerer.cs) (`Lower(Compilation, EishoEmitOptions?)`).

1. **Stage 1 — `MetadataLowerer` (`src/Maho/Lowering/Metadata/MetadataLowerer.cs`)**
   - Emits `ModuleRef`, topological `Namespace` trie (row `0` = global root), `TypeDef`, `FieldDef`, `FuncDef`, property getter/setter `FuncDef`s, `AttrDef`, `ParamDef` (including tuple enum variant payloads), `GenericParamDef`, `VariantDef`, `PropertyDef`, `AliasDef`, `ConstDef`, `GlobalDef`, `ExtensionDef` (with monotonic `FirstMethod`/`FirstProperty`), `BaseClause`, `TraitConformance`, `ConformanceMemberMap`, `GenericConstraint`, `CustomAttribute` (`[module: ...]`), `IntrinsicBinding`, `MemberDispatchInfo`, `ExternImport`, `NamespaceIndex`, and `ModuleDef`.
   - Resolves cross-module intrinsic types (`Tuple`, `Never`, `Bool`, `Int32`, `Float64`, `Str`, `Char`, `NUInt`) via `TypeRef` when not defined in the current module.
   - Provides shared `internal static` helpers: `EncodeType`, `GetOrCreateTypeToken`, `ResolveCallableToken`, `GetOrCreateTypeSpec`, `GetOrCreateMethodSpec`, `GetOrCreateFieldSpec`.

2. **Stage 2 — `IlLowerer` (`src/Maho/Lowering/IL/`)**
   - `IlLowerer.cs`: orchestration across regular functions/methods, property accessors, and `<ModuleInit>`; fills `LocalVarDef.TypeBlob`, records `ExceptionClauseRow`, patches open-generic offsets past `ConcreteIlEnd`, and sets `TypeInst` sentinel.
   - `IlLowerer.Places.cs`: `TryLowerPlace` (locals, globals, fields, `deref_ref`/`deref_ptr`, `->` arrow hops, tuple elems, array/slice indices, variadic pack indices, scope resolution), `EmitResolvedCall` (`call` / `call.extern` / `call.virt`), literal dispatch, cross-module `MemberRef`.
   - `IlLowerer.Expressions.cs`: `ResolvedTree`-driven operators, short-circuit `&&`/`||`, property/indexer/generic-indexer getters & setters, object/array/variant creation, tuples, collections, `as` casts & `dyn.make`, `default`, `nameof`, `const { ... }`, `Slice.Length` (`agg.slice_len`), lambdas, `MacroInvocationExpression` (`EI0004`).
   - `IlLowerer.ControlFlow.cs`: `if` / `const if`, `while`, `for` / `const for`, `match` (wildcard, variable, enum variant, literal, type patterns), `try`/`catch`/`finally`, labels/`goto`, `yield` (`EI0003`).
   - `IlLowerer.Ownership.cs`: `OwnershipTypeClassifier` integration (`copy`/`move`/`copy_or_move`), lexical `ScopeFrame` LIFO drops (`drop` / `drop.cond` + `drop_flag.set` / `drop.auto`), `borrow.end`, `var.dead`, and `gc.write_barrier`.
   - `DropUnwindBuilder.cs`: synthesizes `DropUnwind` landing pads ending with `resume`.
   - `Monomorphizer.cs`: retained for porting directly into the future `eil2llvmir` lowerer (the compiler pipeline only uses `GetOrCreateTypeInst` for `Std::Tuple<>`).

---

## 2. Top-Level Statements & `ModuleInit`

When a file enables `#pragma toplevel enable`, `SymbolDiscoveryPass` synthesizes a `<ModuleInit>` function with `SpecialFunctionKind.ModuleInit` (instead of a fabricated `"Main"` function).
- If no explicit `Main` exists, `ModuleDef.EntryPointFunc` points to `<ModuleInit>`.
- If both exist, `IlLowerer` calls `<ModuleInit>` at the entry of `Main`.
- `<ModuleInit>` runs non-const dynamic global initializers first, then top-level statements in source order.

---

## 3. Lowering Diagnostics (`EIxxxx`)

Defined in [DiagnosticsManager.Lowering.cs](../src/Maho/Diagnostics/DiagnosticsManager.Lowering.cs):

| Code | Severity | Meaning |
| --- | --- | --- |
| `EI0001` | Error | Unlowered/unsupported expression kind in `IlLowerer` |
| `EI0002` | Error | Unlowered/unsupported statement kind in `IlLowerer` |
| `EI0003` | Error | Deferred `yield` / generator statement |
| `EI0004` | Error | Unexpanded macro invocation reached lowering |
| `EI0005` | Error | Missing resolved symbol/metadata token during lowering |
| `EI0006` | Warning | Lossy or incomplete metadata emitted during lowering |

*(Stdlib iterators such as `SliceIterator<T, D>` and `Array<T, N, D>` are ordinary structs implementing `Iterator<T>` / `Iterable<T, TIterator>` and do not use `yield`.)*

---

## 4. Emitting & Inspecting Artifacts

CLI / `miryo` flags:
- `--emit-meta [file|dir]` → `.eim`
- `--emit-il [file|dir]` → `.eil`
- `--emit-bundle <file|dir>` → `.eib`

Inspect and verify output:
```bash
bin/miryo/miryo build Samples/TestStd --emit-bundle ./out
bin/eisho/tools/eisho-dump ./out/Std.Core.eib - --il --verify
bin/eisho/tools/eisho-dump ./out/Std.Core.eil - --verify
```

