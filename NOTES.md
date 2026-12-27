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


