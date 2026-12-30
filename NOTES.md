# Notes / Future Ideas

### Todo when adding the package manager
- Add an optional **package scope / origin** (e.g. `@scope/name`, reverse-DNS, or registry origin) — or an explicit disambiguator flag so two unrelated local packages that happen to share `ModuleName`, `ModuleVersion`, and `AbiVersion` get distinct linker symbols.
- Keep `AbiVersion` in the identity tuple so ABI-breaking builds never silently mis-link.
- If using an optional UUIDv4 fallback in `.mrpr`/`.mrws`, generate a fresh one in `miryo new` and warn on duplicate IDs within a workspace.
- Consider widening the identity hash in `GetIdentitySegment()` from 64-bit to 128-bit for global-ecosystem margin.
- Optionally add `EilMangler.Demangle(string)` (for `eisho-dump`, linker errors, stack traces) and emit `; demangled: ...` comments / DWARF `DISubprogram` names in `eil2llvmir`.

## Self-Hosted General-Purpose Allocator (Global Allocator Phase 4)

Currently, `GlobalAllocator` (`Samples/TestStd/src/Memory/GlobalAllocator.mh`) defaults to `MallocAllocator` (libc `malloc`/`calloc`/`realloc`/`free`, Valgrind-friendly) on hosted OS targets, and uses stateless `PageHeapAllocator` (`SysVirtualAlloc`/`SysVirtualFree`) when `ALLOCATOR_SELF_HOSTED` is defined.

### Todo after other fixes are done
- Implement a thread-safe, size-classed general-purpose allocator (`mimalloc`-style) to back `ALLOCATOR_SELF_HOSTED` and freestanding builds without depending on libc heap functions:
  - Size-classed slab bins for small objects (avoiding per-allocation heap headers where alignment/slab metadata allows).
  - Direct `PageHeapAllocator` pass-through for large allocations (and over-aligned requests).
  - Thread-local free caches with atomic remote-free queues for cross-thread deallocations.
  - Preserve `AllocateZeroed` skipping redundant `memset(0)` on freshly mapped OS pages.
- Optionally add a generic `LockedAllocator<A>` wrapper (`Mutex<A>`) for sharing single-threaded allocators (`ArenaAllocator`, `SlabAllocator`) across threads.
- Keep `MallocAllocator` available (or configurable via an optional `Allocator:` property in `.mrpr`/`.mrws`) for Valgrind Memcheck debugging.
- Note: true zero-libc binaries also require direct OS syscall wrappers in `Std.Runtime.Platform` (separate from the allocator).

## Bare-Metal / Freestanding Kernel Support

`EntryMode.Freestanding` and `SysMode.Syscall` already exist in `src/Eil2LlvmIr/Emit/LlvmRuntimeEmitter.cs` and `src/Eil2LlvmIr/Target/TargetSpec.cs` (currently Linux-only `_start` using exit syscalls `231` / `94`), and `[RegisterGlobalAllocator]` already allows plugging in a static boot/bump allocator so `Std.Collections`, `String`, and `Box` work without OS calls.

### Todo for bare-metal / OS kernel targets
- **Volatile MMIO primitives:** `VolatileRead<T>` / `VolatileWrite<T>` lowering to LLVM `load volatile` / `store volatile` so hardware register accesses are never folded or reordered.
- **Inline assembly:** Lower inline asm to LLVM inline asm for privileged/arch instructions (`cli`/`sti`/`hlt`, `in`/`out`, `lgdt`/`lidt`, `cr3`/MSRs, `wfi`/`mrs`, `eret`).
- **Placement & ABI attributes** *(follow the existing non-intrinsic `[Inline]` / `[Linkage]` pattern)*:
  - `[Section(".multiboot")]` / `[Section(".text.boot")]` for boot headers, entry stubs, and vector tables.
  - `[Used]` to prevent LLVM DCE / linker GC from stripping unreferenced boot/vector metadata.
  - `[Align(N)]` for page tables (4096), GDT/IDT, and SIMD alignment.
  - `[Naked]` and interrupt/no-red-zone/soft-float codegen options (e.g. `x86_interrupt`, `-mno-red-zone`).
- **Explicit struct layout (`[Packed]` / C-layout):** Required for GDT/IDT descriptors, page-table entries, ACPI/multiboot headers, and MMIO blocks.
- **Bare-metal target & linker plumbing:**
  - Add `*-unknown-none` triples (`x86_64-unknown-none`, `aarch64-unknown-none`, `riscv64-unknown-none`) in `TargetSpec.cs`.
  - Provide a non-Linux `_start` (or user-defined entry point) and a pluggable panic/abort hook (no libc `abort()`).
  - Support linker-script, `-nostdlib`, and `-ffreestanding` flags in `Miryo`.
- **Direct stack allocation (`StackAlloc`):** Lower call-site `alloca <T>, i64 %count` returning a slice/pointer in `LlvmFunctionEmitter.cs`. Guard dynamic `alloca` inside loops with `@llvm.stacksave`/`@llvm.stackrestore` (and prefer fixed-size stack arrays on small kernel stacks).

## Selective Extension Imports / Direct Qualified Extension Calls

Currently, calling an extension method in Maho requires importing the entire namespace with `using <Namespace>;`, which pulls in unrelated symbols and offers no escape hatch when only a single extension is needed.

### Todo (compiler frontend)
- Support selective extension import (e.g. importing a single extension or target type's extension set without importing the whole namespace), and/or
- Support direct qualified invocation of extension members without a `using` directive (so domain-specific extensions in `Std.Text`, `Std.IO`, etc. can be called explicitly without polluting scope).
- Keep inherent primitive extensions in the target type's namespace (e.g. `namespace Std;`), and domain-specific extensions in their category namespace (`Std.Text`, `Std.IO`, `Std.Net`).

## Yielding Generators Inside `try`/`catch`/`finally`

Currently, `yield` / `yield break` inside `try`, `catch`, or `finally` blocks emits a lowering error (`EI0005`), because suspending out of an active exception-handling region requires state-aware unwinding/cleanup transitions.

### Todo
- Track active exception-handling region IDs alongside generator suspension states in `GeneratorLowerer.cs`.
- Synthesize cleanup edges on early `Drop` and exception propagation so `finally` blocks execute on suspend-abort and `catch` blocks stay isolated per state range.

## LLVM IR Layout & Optimization Pass (Enums, Sum Types, ABI)

Single-payload scalar enums (including `Optional<T>` for `i1`, `i8`, `i16`, `i32`, `i64`, `float`, `double`, `ptr`) now lower to typed `{ i32, T }` via `TargetLayoutEngine.MakeTaggedPayloadLayout` with direct `insertvalue` in `AggVariant` and alignment-aware payload offsets (`4` vs `8`), enabling LLVM `SROA`/`ScalarEvolution` to fold simple iterator loops (e.g. `0..10000` sum folded to constant `49995000` and ASCII digits under `-O3`).

Multi-payload enums/unions (e.g. `Result<T, E>`) and non-scalar struct/tuple payloads still fall back to `{ i32, [N x i8] }`, which causes `SROA` byte-shredding (`trunc`/`lshr`/`insertvalue [N x i8]` and `extractvalue`/`zext`/`shl`/`add`) and leaves 8-byte payloads aligned to 4 instead of 8.

### Todo for the IR optimization & bug-fixing pass
- **Aligned word carriers for multi-payload enums/unions:**
  - When all payload variants share the same type `T`, emit `{ <tag>, T }` directly.
  - When variants differ, replace `[N x i8]` with an aligned word carrier matching the max variant alignment (e.g. `[M x i64]` or `i64`/`i128` for ≤16 bytes) instead of `[N x i8]` (align 1), so LLVM keeps whole-word moves/bitcasts without byte-shredding.
  - Keep the discriminant minimal (e.g. `i8` for ≤256 variants, `i16` for ≤65,536) rather than widening the tag to `i64` — e.g. `{ i8, [M x i64] }` lets LLVM insert 7 bytes of padding for 8-byte payloads while keeping `{ i8, i32 }` at 8 bytes and `{ i8, i8 }` at 2 bytes.
- **Direct typed struct/tuple payloads:**
  - Store exact `payloadOffset = AlignUp(tagSize, elem.Align)` on `LlvmTypeInfo` (instead of hardcoded `4`/`8` checks in `EilPlaceProjKind.Variant`) so single-payload enums wrapping structs or tuples (e.g. `Optional<(Int32, Int32)>`) lower cleanly to `{ <tag>, <StructType> }` with direct `insertvalue`/`extractvalue`.
- **Niche optimization (zero-byte tag):**
  - `Optional<T&>`, `Optional<Box<T>>`, and non-null classes → bare `ptr` (`null` = `None`).
  - `Optional<Bool>` → `i8` (`0` = `false`, `1` = `true`, `2` = `None`).
  - Consider packing outer enum `i8` tags into inner struct/enum padding bytes once ABI layout stabilizes.
- **`sret` / pointer-passing for large aggregates & enums (>16 bytes):**
  - Pass and return large enums/structs via `sret` pointer with typed `load`/`store` at aligned payload offsets instead of returning giant by-value aggregates that trigger `SROA` shredding.
- **Audit implicit-cast & width lowering in `IlLowerer` / `LlvmFunctionEmitter`:**
  - Compound assignment intrinsics now coerce `rhs` to the target method's parameter width (`sext`/`zext`/`fpext`/`fptrunc`). Audit remaining intrinsic/operator call paths for any similar mismatches.
  - Emit proper `ret`/`call` coercions if a fallback `{ i32, [N x i8] }` ever meets a typed `{ i32, T }` (currently safe when `AggVariant` matches `slotType`).
- **Slice/Array indexing consistency:**
  - Built-in `Slice`/`Array` range slicing still checks `TryGetRangeIntrinsicKind` for direct intrinsic lowering rather than going through `RangeBounds<NUInt>`; evaluate whether to unify or validate bounds types once the IR pass runs.

### Multi-term collection expression

Resolved: keep unconstrained `[expr : expr : ...]` resolving to `Array<(T1, T2, ...), N>` (no `Dict` intrinsic or default-collection attribute, keeping literals zero-alloc, `no_std`-safe, and consistent across all arities). Target-typed collection expressions use `CollectionAdd<TArgs...>` (whose generic arity defines term count and element types) plus optional `CollectionWith<TArgs...>`. `Dict<K, V, A>` implements `CollectionAdd<K, V>`, and `Array`/`Slice` of tuples accept matching multi-term elements.

## Self-Hosted Rewrite: Token Layout, Cache Lines & Scoped Arenas

During the C# frontend optimization pass, converting `Token` directly into an inline `struct` on AST nodes was evaluated and intentionally **rejected** for C# (and shouldn't be copied literally in a self-hosted Maho rewrite either):
- Putting a 24–32 B `Token` struct directly on AST nodes bloats every node holding multiple tokens (e.g. `IfExpression`, `ForExpression`, `FunctionSignature`) and turns every optional `Token?` into a ~32–40 B `Nullable<Token>` unless replaced with sentinels.
- Passing a 24–32 B struct around parser/lookahead/tooling copies 3–4× more bytes than an 8-byte reference or 4-byte index.
- In C#, `SeparatedSyntaxList<T>` interleaves `T : SyntaxNode` and separator `Token` in `List<SyntaxNode>`, macro hygiene relies on `Token` reference identity (`HashSet<Token>`, `SyntaxContextId` maps), and `SyntaxSpan.Children.cs` / tooling treat `Token` as `SyntaxNode`.
- In C#, the right balance is keeping `Token` as a slim **48-byte `class`** (inherits fieldless `SyntaxNode`; `cachedSpan`/`cachedSource`/`spanSourceCacheFlags`/`ExpansionOrigin` live on `CompositeSyntaxNode`), backed by a flat per-file `SyntaxTrivia[]` on `SourceText` and bit-packed `ulong triviaRanges` — fitting cleanly in a single 64-byte cache line with zero AST bloat.

### Design for the self-hosted Maho rewrite
- **Do NOT inline `struct Token` on AST nodes.** Store lexed tokens in a contiguous flat `TokenData[]` array per file (`TextSpan` 8 B + `ulong triviaRanges` 8 B + `kind`/`matching`/`flags` 4 B ≈ 20 B/token, ~3 tokens per 64-byte cache line, zero GC headers, zero pointer chasing).
- **Store 4-byte `uint` `TokenId` indices on AST nodes** instead of pointers or inline structs — keeping both the token stream cache-dense and AST nodes tiny.
- **Keep macro hygiene identity out-of-band** (explicit `SyntaxContextId` / synthetic token IDs instead of object identity).
- **Use scoped per-phase arenas** rather than one process-lifetime arena so a long-lived compiler server (`maho-server`) never pins 1 GB until exit:
  - Scratch arena reset after each analysis pass.
  - Per-file / per-compilation AST arena dropped on cache eviction or after lowering.
  - Retained symbol/metadata table arena (`TableId` + row index, matching the existing `SymbolHandle`/`EishoCodec` relational design) evicted per project.
- Keep `SourceText` strictly UTF-8 eager byte buffers with byte-offset `TextSpan`s and flat per-file trivia arrays.

## Remaining Features (Lifetimes & Trait Solving)

### Lifetimes & Borrow Checking
- **Region-inference / constraint solver (NLL / Polonius-style):** Replace declared-only `LifetimeOutlives` DFS with per-program-point region variables, `outlives` constraints propagated across assignments/control flow/loops, and fixed-point minimal region solving.
- **Lifetime subtyping & variance on `TypeRef`:** Enforce lifetime-position variance (covariant `&'a T` / `T`, invariant `&'a mut T`, contravariant function parameters) to prevent smuggling shorter lifetimes through invariant containers (e.g. `&mut &'static T`).
- **Higher-ranked trait/function bounds (HRTBs / `for<'a>`):** Represent universally quantified lifetimes in function types and trait bounds.
- **Two-phase borrows, nested reborrow stacks & finer disjointness:** Support `vec.Push(vec.Len())`-style two-phase mutable borrows, nested reborrows (`&mut *r` temporarily freezing `r`), and element-disjoint slice splitting where practical.
- **Implied bounds from well-formedness:** Automatically infer `T : 'a` / `'a : 'b` from signature types like `struct Foo<'a, T : 'a>` without repeating bounds in every `where` clause.
- **Full `T : 'a` / drop-check (`dropck`) reasoning:** Verify destructors cannot observe borrowed fields already dropped earlier in the same scope/graph (plus an opt-out like `#[may_dangle]` if needed).
- **Escape tracking across arbitrary aggregates, collections, `dyn` & indirect calls:** Extend beyond direct `Return`/`Throw`, `ReferentMap`, and known-callee parameter→return linkage.
- **`async` / generator self-referential borrow verification:** Validate borrows held across suspension points (`yield` / `await`) across generated state-machine states.

### Trait Solving & Generic Constraints
- **Intentional design — NO global orphan rule:** Maho allows multiple modules to independently implement traits/extensions for foreign types because callers can disambiguate via `Module::` scoped extension member invocation (and separate `private` extensions remain allowed within a module). Keep conflict detection per-module / ambiguity-driven at lookup time rather than adding a global orphan rule. *(Check non-handle target types like tuples/slices/pointers in `ValidateModuleConformanceUniqueness` if stricter intra-module checking is desired.)*
- **Goal-directed / backtracking trait solver (with cycle handling):** Move beyond direct forward lookup in `CheckGenericConstraint` to support inductive/coinductive cycle handling, backtracking across conditional blanket impls, and deferred obligations while type variables are still unknown.
- **Multi-hop conditional blanket-impl solving & overlap detection:** Prove arbitrarily nested `where` chains (`impl<T : A> B for T`, `impl<T : B> C for T`, ...) and diagnose overlapping non-private blanket impls within a module.
- **Negative impls & structural auto traits:** Support explicit opt-outs (e.g. `!Send`) and compiler-synthesized recursive marker traits propagated through fields.
- **Full generic associated types (GATs) & higher-ranked projection bounds:** Support lending-iterator-style `type Item<'a> where Self : 'a;` and `for<'a> I.Item<'a> : Display`.
- **Associated-type projection equality / canonicalization:** Unify nested/generic projections (`T.Item == U.Item`, `<<T as A>::B as C>::D`) inside generic bodies during inference.
- **Type-inference ↔ trait-bound feedback loop:** Allow trait-impl selection to constrain and infer unknown type variables via a shared unification table.
- **Full `dyn Trait` object-safety & upcasting integration:** Enforce object-safety rules and associated-type-constrained trait objects (`dyn Iterator<Item = i32>`) uniformly through the solver.

### Lazy `let x;` Type Inference (Deferred Type Slots)
Currently, unannotated uninitialized declarations (`let x;`) are rejected with `MH2008` (`ReportCannotInferType`). Do **not** implement this by naively collapsing on the first assignment, because that makes literal typing and control flow order-dependent (e.g. `let x; x = 10; Foo(x)` where `Foo` expects `UInt64`, conflicting `if`/`else` branches, or `let r = &x;` before assignment).

When adding deferred local inference later:
- **Allocate a per-body inference variable (`?T_i`)** when `let x;` has no type annotation and no initializer (keeping `MH2008` or switching to an unused-local warning only after constraint solving is wired).
- **Collect constraints across the whole callable body** before collapsing:
  - Assignments (`x = expr`) constrain `?T_i` with the RHS type (retaining uncollapsed literal kinds rather than forcing `Int32` early).
  - Typed uses (`Foo(x)`, `return x`, binary/cast contexts, `let y: U = x`) push expected-type constraints onto `?T_i`.
  - Unify across branches (`if`/`else`, `match`, loops) so conflicting concrete types report a clear mismatch instead of depending on statement order.
- **Solve & finalize at the end of `ExpressionResolutionPass` (per body):**
  - Substitute the unified concrete type back into `LocalVariableSymbol.Type` and all recorded `ResolvedTree` expression entries referencing `x`.
  - If `?T_i` is constrained only by literal kinds, collapse using the normal literal-defaulting rules (`Int` → `Int32`, `Float` → `Float64`, etc.).
  - If `?T_i` has **no** constraints (completely unused `let x;`), either keep `MH2008` or emit an unused-local warning and skip storage allocation.
  - Because resolution finishes with concrete `TypeRef`s on every local, `LifetimeAnalysisPass`, `Ownership`, and `IlLowerer` require no changes.

## Production-Grade Gaps (Remaining Roadmap)

*(Cross-references already detailed above: Package Manager, Self-Hosted General-Purpose Allocator, Bare-Metal / Freestanding, Selective Extension Imports, `yield` in `try`/`catch`/`finally`, Enum/Sum-Type ABI & `sret`, Lifetimes & Trait Solving, and Lazy `let x;`.)*

### Language & Type System
- **Richer pattern matching:** Add match guards (`Some(x) if x > 0 =>`), or-patterns (`A | B =>`), range patterns (`'a'..='z' =>`), slice patterns (`[head, ..tail] =>`), and nested tuple/rest patterns (`(a, ..)`).
- **Const generics / compile-time evaluation maturity:** Full parity across `const` functions, array lengths, and generic specialization diagnostics.
- **`async`/`await`:** Language-level async state machines and executor/runtime integration.

### Codegen, ABI & Low-Level Systems
- **Debug info (DWARF / PDB):** Emit `DISubprogram`, `DIFile`, `DILocation`, and `!dbg` metadata in `src/Eil2LlvmIr/` so `--debug` builds step and inspect locals in `gdb`/`lldb`.
- **Demangled symbols & crash diagnostics:** Add `EilMangler.Demangle` for linker errors, stack traces, and `eisho-dump`.
- **SIMD / vector types & target-feature intrinsics:** Portable `Simd<T, N>` and arch-specific intrinsics (SSE/AVX, NEON).
- **Sanitizers & hardening:** First-class flags for ASan/UBSan/TSan, stack canaries, LTO/PGO, and bounds/overflow check toggles decoupled from `--debug`/`--release`.
- **FFI ergonomics & ABI verification:** Automated C header binding generation and SysV/Win64 struct-by-value, varargs, and callback verification tests.
- **Cross-compilation sysroot support:** Complete Linux/macOS/Windows/WASI cross-target linking alongside the bare-metal work above.

### Tooling & Ecosystem
- **Real `miryo test` runner:** Replace the current check-only stub with `[Test]` discovery, assertions, filtering, parallel execution, and a benchmark harness.
- **Static linter & fix-its:** Unused/perf/idiom lints and automated fix application (`miryo fix`).
- **Coverage & binary profiling:** LLVM source-based coverage (`-fprofile-instr-generate` / `llvm-cov`) and binary-level benchmarking.
- **Editor/LSP maturity:** Debug Adapter Protocol (DAP), refactoring actions (extract function/variable, inline, full workspace rename), and richer inlay hints.

### Standard Library Gaps
- TLS/HTTPS, structured logging/tracing, date/timezones, regex, JSON/serialization, crypto/CSPRNG, process/signal ergonomics, full Unicode normalization/grapheme segmentation, and cross-platform filesystem/path edge cases.
