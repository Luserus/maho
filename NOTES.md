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

