# Eisho Intermediate Language (EIL) Specification (v1.0)

EIL is a language-agnostic, **non-SSA, mutable-place CFG** bytecode stored inside the `#IL` (`IL\0\0`) section. It is implemented in `src/EishoCodec/IL/`.

---

## 1. Core Design Principles

1. **Non-SSA mutable places & 3-sigil grammar:** Basic blocks are `@0, @1, ...` (zero block parameters and no `phi` nodes). Parameters and declared source locals/drop flags are `$0, $1, ...` (declared with `var $N` at the top). Compiler temporaries are `%0, %1, ...` (omitted from top-level `var` declarations and written inline, non-SSA by rule so frontends may reuse temp slots).
2. **Unified table-token type system:** Every type reference—including `Std::Tuple<>` (Maho's unit type), `Never`, `Bool`, integers, and floats—is a 4-byte LE `MetaToken`. There is no `ret.void` or `const.unit`.
3. **Intrinsics via ordinary `call`:** Pure ALU, bitwise, comparison, numeric conversion, and OS syscall operations are lowered as ordinary `call` instructions targeting `FuncDef`/`MemberRef` rows bound in `IntrinsicBinding` (`0x2B`) with canonical `OpOrSysId` codes.
4. **Concrete vs. Open-Generic split:** Concrete bodies occupy `[0 .. ConcreteIlEnd)` (4-byte aligned between bodies, 8-byte aligned at `ConcreteIlEnd`). Open/parametric generic bodies occupy the strippable tail `[ConcreteIlEnd .. Total)`.
5. **Explicit ownership & drops:** Concrete bodies use explicit `copy`/`move`, `$df` drop flags (`drop_flag.set` + `drop.cond`), `borrow.shared`/`borrow.mut`/`borrow.end`, and `DropUnwind` landing pads. Open-generic bodies may additionally use `copy_or_move`, `drop.auto`, and `const.param`.

---

## 2. Binary Body Layout

### `EilBodyHeader` (16 bytes, explicit layout)

| Offset | Size | Field | Description |
| --- | --- | --- | --- |
| `0` | 2 B | `Version` | Current version: `1` |
| `2` | 2 B | `Flags` | `EilBodyFlags` bitmask |
| `4` | 2 B | `ParamCount` | Number of parameters (`$0 .. $ParamCount-1`) |
| `6` | 2 B | `VarCount` | Total slots (`params + locals + drop flags + temps`) |
| `8` | 4 B | `BlockCount` | Number of basic blocks (`@0 .. @BlockCount-1`) |
| `12` | 2 B | `TempCount` | Trailing temporary slots (`%0 .. %TempCount-1`), at indices `[VarCount - TempCount .. VarCount)` |
| `14` | 2 B | `Reserved` | Must be `0` |

`EilBodyFlags`: `IsOpenGeneric (1<<0)`, `HasHiddenDropFlags (1<<1)`, `HasLoans (1<<2)`, `HasGcOps (1<<3)`, `HasUnsafeOps (1<<4)`, `HasDebugMarkers (1<<5)`, `IsAsyncOrGen (1<<6)`, `HasVarArgs (1<<7)`.

Following the header is a sequence of `BlockCount` blocks. Each block encodes `instCount: uleb128` followed by `instCount` variable-length instructions.

---

## 3. Places, Operands & Constants

### `EilPlace`
Header byte: `rootKind = header & 0x3` (`0 = Var($N)`, `1 = Global(MetaToken)`), `projCount = header >> 2` (`63` escapes to `uleb128`).
Projections (`EilPlaceProjKind`):
- `0 Field(MetaToken)`, `1 FieldSpec(MetaToken)`, `2 Index(Operand, flags: u8)`
- `3 DerefRef`, `4 DerefPtr`
- `5 Variant(MetaToken, fieldIdx: u8)`, `6 TupleElem(uleb128)`, `7 PackElem(Operand)`
- `8 Slice(start: Operand, len: Operand, flags: u8)`, `9 DynData(MetaToken)`

### `EilOperand`
Tag byte (`EilOperandKind`): `0 Copy(Place)`, `1 Move(Place)`, `2 CopyOrMove(Place)`, `3 Read(Place, flags: u8)`, `4 Const(EilConst)`.

### `EilConst`
Tag byte (`EilConstKind`):
- `0 Int(typeTok, zigzag_sleb128)`
- `1 Float(typeTok, width: 2|4|8, LE IEEE-754)`
- `2 Str(typeTok, userStringOffset: uleb128)`
- `3 Null(typeTok)`
- `4 Def(constDefTok)`
- `5 Init(initKind: ZeroInit|Default|Undef|RawBlob, typeTok, blobOffset: uleb128)`
- `6 Param(typeTok, genericParamIndex: uleb128)`

---

## 4. Opcode Table (`0x00..0x79`, `0x80..0xEF` reserved, `0xFF` escape)

Terminators are marked **(T)**. Every basic block must be non-empty and end with exactly one terminator.

### `0x00..0x0F` — Meta, Traps, Hints & Diagnostics
| Code | Mnemonic | Description |
| --- | --- | --- |
| `0x00` | `nop` | No operation |
| `0x01` | `unreachable` **(T)** | Marks unreachable path |
| `0x02` | `trap` **(T)** | Traps with `EilTrapReason` |
| `0x03` | `debug.break` | Debugger breakpoint |
| `0x04` | `debug.loc` | `fileRow: u32, line: u32, col: u32` |
| `0x05` | `assume` | Optimizer assumption on operand |
| `0x06` | `assert.init` | Debug init assertion on place |
| `0x07` | `hint.branch` | Branch weight hint (`u8`) |
| `0x08` | `hint.inline` | Inline mode hint (`u8`) |
| `0x09` | `hint.gc_safe` | GC safepoint hint |

### `0x10..0x1F` — Lifecycle, Ownership, Borrows & Drops
| Code | Mnemonic | Description |
| --- | --- | --- |
| `0x10` | `var.live` | Begins variable lifetime (`varIdx`) |
| `0x11` | `var.dead` | Ends variable lifetime (`varIdx`) |
| `0x12` | `assign.init` | Initializes uninitialized place (no old-value drop) |
| `0x13` | `assign` | Overwrites initialized place (drops old value if needed) |
| `0x14` | `assign.raw` | Raw unsafe overwrite (`HasUnsafeOps`) |
| `0x15` | `borrow.shared` | Shared borrow (`EilBorrowKind`) |
| `0x16` | `borrow.mut` | Exclusive mutable borrow (`EilBorrowKind`) |
| `0x17` | `reborrow` | Reborrow from existing ref |
| `0x18` | `borrow.end` | Ends loan (`loanVar`) |
| `0x19` | `addr.of` | Raw pointer address-of (`HasUnsafeOps`) |
| `0x1A` | `drop` | Unconditional drop on place |
| `0x1B` | `drop.cond` | Drop place if explicit drop-flag var `$df` is live |
| `0x1C` | `drop.auto` | Open-generic only; resolved during monomorphization |
| `0x1D` | `drop_flag.set` | Sets explicit drop flag `$df` to `0` or `1` |

### `0x20..0x2F` — Constant Payload Tags
`ConstInt (0x20)`, `ConstFloat (0x21)`, `ConstStr (0x22)`, `ConstNull (0x23)`, `ConstDef (0x24)`, `ConstInit (0x25)`, `ConstParam (0x26)` (encoded inline via `EilConst`).

### `0x30..0x3F` — Control Flow, Calls & Exceptions
| Code | Mnemonic | Description |
| --- | --- | --- |
| `0x30` | `br` **(T)** | Unconditional jump `@target` |
| `0x31` | `br.if` **(T)** | Conditional branch `cond, @then, @else` |
| `0x32` | `switch` **(T)** | Multi-way jump `scrut, @default, [val => @bb...]` |
| `0x33` | `select` | Branchless conditional select |
| `0x34` | `call` | Direct call (`FuncDef`, `FuncInst`, `MethodSpec`, `MemberRef`, or `IntrinsicBinding`) |
| `0x35` | `call.virt` | Virtual slot call (`ownerType, slot, args...`) |
| `0x36` | `call.dyn` | Dynamic trait-object call (`fat, traitType, slot, args...`) |
| `0x37` | `call.indirect` | Indirect function pointer / closure call |
| `0x38` | `call.extern` | Foreign ABI import call (`ExternImport`) |
| `0x39` | `tailcall` **(T)** | Tail call |
| `0x3A` | `ret` **(T)** | Return operand (unit functions return `Std::Tuple<>`) |
| `0x3B` | `throw` **(T)** | Throw exception operand |
| `0x3C` | `rethrow` **(T)** | Rethrow active exception |
| `0x3D` | `resume` **(T)** | Resume unwind from `DropUnwind` / `Finally` |
| `0x3E` | `catch.val` | Extracts caught exception value inside catch handler |

### `0x40..0x4F` — Casts, Trait Objects & Optionals
`cast.bit (0x40)`, `cast.ptr (0x41)`, `cast.ptr_int (0x42)`, `cast.upcast (0x43)`, `cast.downcast (0x44)`, `cast.is_type (0x45)`, `dyn.make (0x46)`, `dyn.data (0x47)`, `dyn.vtable (0x48)`, `opt.some (0x49)`, `opt.unwrap (0x4A)`, `opt.is_some (0x4B)`, `cmp.is_null (0x4C)`.

### `0x50..0x5F` — Aggregates, Variants, Closures & Variadic Packs
`agg.struct (0x50)`, `agg.tuple (0x51)`, `agg.array (0x52)`, `agg.array_repeat (0x53)`, `agg.slice (0x54)`, `agg.slice_ptr (0x55)`, `agg.slice_len (0x56)`, `agg.variant (0x57)`, `agg.untagged (0x58)`, `agg.discriminant (0x59)`, `agg.discriminant_set (0x5A)`, `agg.closure (0x5B)`, `agg.fn_ptr (0x5C)`, `pack.make (0x5D)`, `pack.len (0x5E)`, `pack.expand (0x5F)`.

### `0x60..0x6F` — Memory, Allocation, GC Runtime & Atomics
`alloc.stack (0x60)`, `alloc.gc_obj (0x61)`, `alloc.gc_array (0x62)`, `gc.box (0x63)`, `gc.unbox (0x64)`, `gc.write_barrier (0x65)`, `gc.pin (0x66)`, `gc.unpin (0x67)`, `ptr.offset (0x68)`, `ptr.diff (0x69)`, `mem.copy (0x6A)`, `mem.move (0x6B)`, `mem.fill (0x6C)`, `mem.fence (0x6D)`, `atomic.load_store (0x6E)`, `atomic.rmw_cas (0x6F)`.

### `0x70..0x79` — Type Queries, Reflection Tokens & Const Eval
`type.sizeof (0x70)`, `type.alignof (0x71)`, `type.strideof (0x72)`, `type.offsetof (0x73)`, `type.trait_query (0x74)`, `type.token (0x75)`, `func.token (0x76)`, `field.token (0x77)`, `const.eval (0x78)`, `inst.method_spec (0x79)`.

---

## 5. Canonical Intrinsic Registry (`EilIntrinsicOps`)

Stored in `IntrinsicBinding.OpOrSysId`:
- `0x0001..0x00FF`: Intrinsic type identity (`TypeNever=0x0001`, `TypeBool=0x0002`, `TypeI8..TypeI128`, `TypeU8..TypeU128`, `TypeISize`, `TypeUSize`, `TypeF16..TypeF64`, `TypeChar`, `TypeStr`, `TypeObject`, `TypeClass`, `TypeStruct`, `TypeFunction`, `TypeManagedRef`, `TypeTuple=0x0019`, `TypeOptional`, `TypeSlice`, `TypeArray`).
- `0x0100..0x01FF`: Integer ALU (`AddWrap=0x0100` .. `MaxU=0x0119`).
- `0x0200..0x02FF`: Float ALU (`FAdd=0x0200` .. `Trunc=0x020E`).
- `0x0300..0x03FF`: Bitwise & shifts (`BitAnd=0x0300` .. `Bswap=0x030D`).
- `0x0400..0x04FF`: Comparisons (`IEq=0x0400` .. `RefEq=0x0418`).
- `0x0500..0x05FF`: Numeric conversions (`CastIntS=0x0500` .. `F2ICheck=0x050A`).
- `0x0600..0x06FF`: Cross-platform OS / runtime syscalls (`SysRead=0x0600` .. `RdTsc=0x0624`).

`EilIntrinsicOps.ResolveId` parses both bare names (e.g. `"Add"`) and qualified Maho signatures (e.g. `"Int32.Add(Int32, Int32)"`, `"Int32.Cast<Int64>()"`, `"Sys.Write"`).

---

## 6. Name Mangling (`EilMangler`)

Prefix: `_E`, length-prefixed path segments, Itanium-style base-36 back-reference compression (`S_`, `S0_`, ...), generic arg list `I...E`, and collision-proof reserved tags:
- `G`: property getter (`_E3App3BoxG5Value`)
- `P`: property setter (`_E3App3BoxP5Value`)
- `C` / `D` / `O` / `L` / `Y` / `X`: closures, glue thunks (`Yc` copy glue, `Ym` move glue), and synthesized helpers
- `H<32-hex>`: true 128-bit digest for const-generic payloads > 32 bytes

---

## 7. Ownership & Verifier Rules (`EilVerifier`)

`EilVerifier.Verify(body, isConcrete, allowManaged, isUnsafe)` checks:
1. `ParamCount <= VarCount` and `BlockCount > 0`.
2. Every block is non-empty and ends with **exactly one** terminator (no terminator mid-block).
3. All `br` / `br.if` / `switch` targets and variable indices are in bounds.
4. Concrete bodies (`isConcrete = true`) forbid `IsOpenGeneric`, `copy_or_move`, `drop.auto`, and `const.param`.
5. `allowManaged = false` forbids GC allocation/barrier/pin opcodes.
6. `isUnsafe = false` forbids `assign.raw`, `addr.of`, and `deref_ptr`.
7. Custom `Move.Move(this mut&, src: self mut&)` suppresses drop on `src` (Rust-style).

