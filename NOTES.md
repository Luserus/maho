# Notes / Future Ideas

## Module Identity & Rust-Style Disambiguation (for Package Manager)

Currently, `LoadedModule.GetIdentitySegment()` (`src/Eil2LlvmIr/Graph/ModuleGraph.cs`) keeps `ModuleName` as a single unsplit `EilMangler` segment and appends a 64-bit identity hash over `(ModuleName, ModuleVersion, AbiVersion)` — keeping ABI stable across body-only edits while separating versions and ABI revisions.

`EishoFormat`'s 128-bit `ContentHash` (`ContentHashLo`/`ContentHashHi`) and `ModuleRefRow.FingerprintGuid` stay strictly for cache/content validation — **never** put content hashes into linker symbol names (breaks dynamic linking, ABI stability, and incremental builds).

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
