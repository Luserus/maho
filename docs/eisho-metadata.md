# Eisho Metadata Schema Specification (v1.0)

This is the normative specification for the language-agnostic Eisho binary metadata format implemented by `src/EishoCodec/`. All multi-byte integers are **little-endian**. All tables and sections are aligned to **8 bytes** (`EishoFormat.SectionAlignment`).

---

## 1. Container Formats & Magic Bytes

Every Eisho artifact starts with a 4-byte ASCII FourCC magic value stored little-endian:

| Extension | Magic FourCC | Constant | Purpose |
| --- | --- | --- | --- |
| `.eim` | `EIMD` | `EishoFormat.MetaMagic` | Unified Eisho module container (`META`, `IL\0\0`, optional `DBG\0`, optional `EXT\0`) |
| `.eil` | *(text)* | — | Human-readable EIL disassembly text emitted by `--emit-il` / `EishoBuilder.BuildIlText` |
| `.eiext` | `EIEX` | `EishoFormat.ExtFileMagic` | Standalone extension / language-specific sidecar |
| `.eipdb` | `EIDB` | `EishoFormat.DebugMagic` | Standalone debug info container (`SRCF`, `SPNS`, `SQPT`, `LSCP`, heaps) |

Section FourCC tags: `DIR\0`, `META`, `IL\0\0`, `STR\0`, `US\0\0`, `BLOB`, `GUID`, `DATA`, `DBG\0`, `NMAP`, `EXT\0`.

Native binary embedding uses:
- ELF64 / PE32+: `NativeMetaSection` (`.eisho.meta` family defined in `EishoFormat`).
- Mach-O 64: `MachOSegment` + `MachOMetaSection`.

Version: `MajorVersion = 1`, `MinorVersion = 0`.
Sentinels: `NoneIndex = 0xFFFF_FFFF` (`uint.MaxValue`), `NoneSlot = 0xFFFF` (`ushort.MaxValue`).

---

## 2. `MetaToken` Encoding (`8 + 24` Bits)

Every cross-table reference is a fixed 4-byte unsigned little-endian integer (`MetaToken`):

```
 31       24 23                    0
+----------+-----------------------+
| TableId  |       RowIndex        |
+----------+-----------------------+
   8 bits            24 bits
```

- Up to **256** table slots (current schema uses `0x01..0x32`; `0x33..0xFD` reserved).
- Up to **16,777,215** rows per table (`0x00_000000` is `MetaToken.Null`).
- `TableId = 0x00` is `Invalid`, `0xFE` is `RuntimeSynthetic`, `0xFF` is `ExtendedEscape`.

---

## 3. `.eim` File Layout

```
[ MetaFileHeader (96 B) ]
[ TableDirectoryEntry[TableCount] (16 B each, ascending TableId) ]
[ SectionDescriptor[5] (24 B each: STR, US, BLOB, GUID, DATA) ]
[ 8-byte aligned tables ... ]
[ 8-byte aligned heaps: #Strings, #UserStrings, #Blobs, #GUID, #Data ]
```

- `ValidTablesMask` is a 256-bit bitmask (`TableMask256`) supporting `PopCount`-based O(1) table directory indexing.
- `HeaderCrc32` (at byte offset `60`) covers the header (with the CRC field zeroed), table directory, and section descriptors.
- `ContentHashLo` / `ContentHashHi` form a 128-bit deterministic content hash over all payload bytes starting at the first aligned section offset.

---

## 4. Packed 64-Bit Flags

`TypeDefRow` and `FuncDefRow` pack flags + kind enums into a single 8-byte `PackedFlags` field (keeping both rows at exactly **32 bytes**):

- **`TypeDefRow.PackedFlags` (64 b):**
  - Bits `0..47`: `TypeFlags` (accessibility, `Static`, `Sealed`, `Readonly`, `Unsafe`, `Intrinsic`, `Partial`, `Closed`, `NonInherit`, `Const`, `ConstOnly`, `Managed`, `IsExported`, `IsGenericDef`, `HasGenericFields`, `IsCopy`, `IsTriviallyCopy`, `HasCustomCopy`, `HasImplicitAddrOf`, `HasBaseClause`, `HasLinearizedBases`, `HasProperties`, `HasCustomAttrs`, `IsMacroGenerated`, etc.)
  - Bits `48..55`: `KindFlags` (8-bit kind-specific flags, e.g., `DiscriminantPrim` for `Enum`)
  - Bits `56..63`: `TypeKind` (`Struct`, `Class`, `Trait`, `Attribute`, `Union`, `Enum`)

- **`FuncDefRow.PackedFlags` (64 b):**
  - Bits `0..47`: `FuncFlags` (accessibility, `Static`, `Virtual`, `Override`, `Readonly`, `Unsafe`, `UnsafeOnly`, `Const`, `ConstOnly`, `Extern`, `Exported`, `TraitScoped`, `Intrinsic`, `Partial`, `Untagged`, `Literal`, `HasBody`, `IsOpenGenericBody`, `UsesManaged`, `AlwaysInline`, `HasDispatchInfo`, `IsGenericDef`, `IsMacroGenerated`, etc.)
  - Bits `48..51`: `KindSpecific` (4 b)
  - Bits `52..55`: `CallingConventionKind` (`Default=0`, `C=1`, `StdCall=2`, `FastCall=3`, `SysV64=4`, `Win64=5`, `VectorCall=6`)
  - Bits `56..63`: `SpecialFunctionKind` (`None=0`, `Literal=1`, `Ctor=2`, `StaticCtor=3`, `Dtor=4`, `Deconstruct=5`, `Operator=6`, `Lambda=7`, `DropGlue=8`, `Thunk=9`, `CopyGlue=10`, `MoveGlue=11`, `ModuleInit=12`)

---

## 5. Complete Table Directory (`0x01..0x32`)

**Range invariant:** Tables marked **Sentinel** append one extra trailing row whose `First*` fields hold the end cursor of each child table, so row `i`'s children are always the half-open slice `[row[i].FirstX .. row[i+1].FirstX)`.
**Sort invariant:** Tables marked **Sorted** are sorted by their primary key for O(log N) binary search.

### Tier 1 — Core Source-of-Truth (`0x01..0x20`)

| ID | Table | Stride | Invariant | Purpose |
| --- | --- | --- | --- | --- |
| `0x01` | `ModuleDef` | 56 B | 1 row | Module identity (`NameStr`, `ModuleVersionStr`, `AbiVersion`), flags, `EntryPointFunc`, `TopLevelTypeEnd`, `NestedTypeEnd`, `FreeFuncEnd`, `MemberFuncEnd`, `ExtensionFuncEnd`, `ConcreteIlEnd` |
| `0x02` | `ModuleRef` | 16 B | — | Referenced external modules |
| `0x03` | `Namespace` | 16 B | Sentinel | Topological namespace trie (`ParentNs = 0` is global root) |
| `0x04` | `ExportedType` | 16 B | — | Type forwarders |
| `0x05` | `TypeDef` | 32 B | Sentinel | Types (`PackedFlags`, `Owner`, `FirstGenericParam`, `FirstField`, `FirstMethod`, `FirstVariant`) |
| `0x06` | `AttrDef` | 20 B | Sentinel | Custom attribute definitions |
| `0x07` | `FuncDef` | 32 B | Sentinel | Free functions, member/extension/local methods, property accessors, `ModuleInit` |
| `0x08` | `PropertyDef` | 28 B | — | Properties (`BackingField`, `GetterFunc`, `SetterFunc`) |
| `0x09` | `FieldDef` | 20 B | Sentinel | Type fields and struct-enum variant fields (fields can own generic params) |
| `0x0A` | `ParamDef` | 12 B | — | Function parameters, attribute parameters, and tuple-enum variant payloads |
| `0x0B` | `GenericParamDef` | 20 B | — | Type/const/lifetime/variadic generic parameters |
| `0x0C` | `VariantDef` | 16 B | — | Enum variants (`EnumUnit`, `EnumTuple`, `EnumStruct`) and union members (`UnionMember`) |
| `0x0D` | `AliasDef` | 20 B | Sentinel | Type/symbol aliases and associated types |
| `0x0E` | `ConstDef` | 20 B | — | Compile-time constants (inline scalar or `ConstValue` row) |
| `0x0F` | `GlobalDef` | 24 B | Sentinel | Module-level globals |
| `0x10` | `ExtensionDef` | 28 B | Sentinel | Extension blocks (`FirstGenericParam`, `FirstMethod`, `FirstProperty`) |
| `0x11` | `BaseClause` | 16 B | Sorted(`Owner`) | Declared base types / trait bounds |
| `0x12` | `TraitConformance` | 32 B | Sentinel | Trait conformance implementations |
| `0x13` | `ConformanceMemberMap` | 8 B | — | Trait member → concrete member mapping |
| `0x14` | `GenericConstraint` | 16 B | Sorted(`Owner`) | Type bounds and lifetime outlives constraints |
| `0x15` | `TypeRef` | 16 B | — | External type references (`ResolutionScope`, `NamespaceStr`, `NameStr`, `GenericArity`) |
| `0x16` | `MemberRef` | 16 B | — | External function/method/field/variant/attr references |
| `0x17` | `TypeSpec` | 8 B | — | Interned constructed/compound type signatures (`SignatureBlob`, `Hash32`) |
| `0x18` | `MethodSpec` | 8 B | — | Generic method instantiation (`MethodToken`, `InstantiationBlob`) |
| `0x19` | `FieldSpec` | 12 B | — | Generic field instantiation (`OwnerType`, `FieldOrGlobalToken`, `InstantiationBlob`) |
| `0x1A` | `ExternImport` | 16 B | — | Foreign ABI import descriptors |
| `0x1B` | `CustomAttribute` | 12 B | Sorted(`Target`) | Applied `[attr(...)]` including `[module: ...]` targeting `ModuleDef#0` |
| `0x1C` | `ConstValue` | 8 B | — | Non-inline constant payloads (strings, >32-bit ints, floats, aggregates) |
| `0x1D` | `ModuleDirective` | 12 B | — | Module-level directives |
| `0x1E` | `FunctionBody` | 32 B | — | `#IL` offset/length, `MaxStackOrRegs`, `BodyFlags`, local/exception/deferred cursors |
| `0x1F` | `LocalVarDef` | 8 B | — | Per-body local variable types & flags |
| `0x20` | `ExceptionClause` | 24 B | — | `Catch`, `Finally`, `DropUnwind` byte ranges relative to body start |

### Tier 2 — Monomorphization Outputs (`0x21..0x24`, optional)

| ID | Table | Stride | Invariant | Purpose |
| --- | --- | --- | --- | --- |
| `0x21` | `TypeInst` | 48 B | Sentinel | Concrete instantiated generic types (e.g. `Std::Tuple<>` = `_E3Std5TupleIE`) |
| `0x22` | `FuncInst` | 40 B | — | Concrete specialized functions/methods |
| `0x23` | `FieldInst` | 32 B | — | Concrete instantiated generic fields / variadic pack elements |
| `0x24` | `GlobalInst` | 32 B | — | Concrete instantiated generic globals |

### Tier 3 — Precomputed Accelerators (`0x25..0x2A`, optional/strippable)

| ID | Table | Stride | Invariant | Purpose |
| --- | --- | --- | --- | --- |
| `0x25` | `NamespaceIndex` | 12 B | Sorted(`NamespaceRow`, `NameStr`) | O(log N) namespace lookup |
| `0x26` | `LinearizedBase` | 8 B | Sorted(`TypeToken`) | Precomputed C3 linearization order |
| `0x27` | `TypeLayout` | 28 B | Sorted(`TypeToken`) | Precomputed size, alignment, stride, layout flags |
| `0x28` | `FieldLayout` | 8 B | Sorted(`FieldToken`) | Precomputed field byte offsets |
| `0x29` | `VTableLayout` | 12 B | Sorted(`OwnerType`, `TraitToken`) | Precomputed vtable slot entries |
| `0x2A` | `OwnershipSummary` | 16 B | Sorted(`FuncToken`) | Precomputed borrow/move/drop summaries |

### Tier 4 — Sparse Side Tables (`0x2B..0x2E`)

| ID | Table | Stride | Invariant | Purpose |
| --- | --- | --- | --- | --- |
| `0x2B` | `IntrinsicBinding` | 20 B | Sorted(`Target`) | Canonical `OpOrSysId` binding for intrinsic types/functions/syscalls |
| `0x2C` | `ConstExprTemplate` | 20 B | Sorted(`OwnerToken`) | Serialized const-generic expression templates |
| `0x2D` | `MemberDispatchInfo` | 12 B | Sorted(`MemberToken`) | Explicit trait token & assigned `VTableSlot` |
| `0x2E` | `DefaultInit` | 16 B | Sorted(`Target`) | Default field/parameter initialization payloads |

### Debug Tables (`0x2F..0x32`, stored in `.eipdb` / `DBG\0` section)

| ID | Table | Stride | Invariant | Purpose |
| --- | --- | --- | --- | --- |
| `0x2F` | `SourceFile` | 16 B | — | Source file paths & hashes |
| `0x30` | `SourceSpan` | 16 B | Sorted(`Target`) | Symbol declaration source spans |
| `0x31` | `SequencePoint` | 12 B | — | IL offset → line/column mappings |
| `0x32` | `LocalScope` | 16 B | — | Lexical local variable scopes |

---

## 6. Heaps

- **`#Strings` (`STR\0`):** Null-terminated UTF-8 identifier/name heap (offset `0` is empty string `""`).
- **`#UserStrings` (`US\0\0`):** String literal pool referenced by `const.str` and custom attributes.
- **`#Blobs` (`BLOB`):** Length-prefixed binary blobs for type signatures, generic instantiations, constant payloads, and serialized custom attributes.
- **`#GUID` (`GUID`):** 16-byte module fingerprint GUIDs.
- **`#Data` (`DATA`):** Read-only static data bytes (large constants, tables).

### Type Signature Encoding (`TypeSignatureCodec`)

`#Blobs` type signatures are **100% table-token-only** (no hardcoded primitive type tags like `Unit`/`I32`/`Bool` — every nominal type including `Std::Tuple<>` and `Never` references a `MetaToken`). Composite constructors wrap inner signatures: `Pointer`, `Reference`, `ManagedReference`, `Slice`, `Array`, `Optional`, `Tuple`, `Union`, `Untagged`, `Dyn`, `Function`, `Generic`, `TypeVar`, `MethodVar`, `LifetimeVar`, `Self`, `DerivedSelf`, `Projection`, `Literal`, `PackIndex`.

---

## 7. Inspection Tool (`eisho-dump`)

```bash
bin/eisho/shims/eisho-dump <file> [options]
```

Supports `.eim`, `.eiext`, `.eipdb`, and native ELF64/PE32+/Mach-O 64 binaries with embedded Eisho sections.

Key flags (all value-taking long options use `--flag=<value>`):
- `--header`, `--sections`, `--table=<name|0xID>`
- `--strings`, `--user-strings`, `--blobs`
- `--il`, `--raw-tokens`
- `--verify` (validates sentinels, sort order, topology, `ContentHash`, and EIL bodies; exits `1` on failure)
- `--format=<text|json>`

