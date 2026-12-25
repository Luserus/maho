# Maho Diagnostic Code Registry

Complete registry of active compiler diagnostic codes (`MHxxxx`) emitted by `src/` and `DiagnosticsManager`. For Eisho lowering and `eil2llvmir` backend codes (`EI0xxx`–`EI1xxx`), see [`lowering.md`](lowering.md#4-eisho-diagnostics-eixxxx).

## Severity Summary
- **Error**: Fails compilation (exit code `1`).
- **Warning** (`MH3xxx`): Non-fatal; promoted to error with `-Werror` / `--warnings-as-errors`.
- **Hint** (`MH4xxx`): Editor-only faded hint (LSP severity `4`, `DiagnosticTag.Unnecessary`); omitted from CLI text/pretty output and excluded from `Info` counts, preserved in JSON output.

---

## 1. Internal & ABI Contracts (`MH0000`–`MH0099`)

| Code | Description |
| :--- | :--- |
| `MH0000` | Unspecified/internal compilation diagnostic fallback. |
| `MH0003` | Command-line error (invalid flag, missing argument, bad option value). |
| `MH0020` | Intrinsic type fails required memory layout / field / generic ABI contract. |
| `MH0021` | Syntax requires an intrinsic type or operator trait that was not declared or failed verification. |

---

## 2. Syntax, Grammar & Directives (`MH0100`–`MH0239`)

### 2.1 Lexical (`MH0100`–`MH0107`)
| Code | Description |
| :--- | :--- |
| `MH0100` | Bad / unrecognized token in source text. |
| `MH0101` | Unterminated string literal. |
| `MH0102` | Unterminated character literal. |
| `MH0103` | Empty character literal `''`. |
| `MH0104` | Unterminated multi-line comment. |
| `MH0105` | Invalid escape sequence in string or character literal. |
| `MH0106` | Invalid `\u{...}` Unicode scalar escape. |
| `MH0107` | Character literal contains more than one Unicode scalar value. |

### 2.2 Parser & Modifiers (`MH0120`–`MH0131`)
| Code | Description |
| :--- | :--- |
| `MH0120` | Expected token / unexpected token during parsing. |
| `MH0121` | Expected expression. |
| `MH0122` | Expected identifier. |
| `MH0123` | Expected type syntax. |
| `MH0124` | Expected declaration/function/property body. |
| `MH0125` | Default generic constraint violation / uninitialized alias variable. |
| `MH0126` | Expected generic parameter. |
| `MH0127` | Expected pattern syntax. |
| `MH0128` | Invalid modifier for declaration item (or missing required modifier, e.g. `static` on globals). |
| `MH0129` | Modifier out of canonical order. |
| `MH0130` | Duplicate modifier. |
| `MH0131` | Conflicting modifiers. |

### 2.3 Directives, Entry Points & Extensions (`MH0160`–`MH0172`)
| Code | Description |
| :--- | :--- |
| `MH0160` | Top-level statements used without `#pragma toplevel enable`. |
| `MH0161` | Multiple files attempting to declare top-level statements. |
| `MH0162` | `global using` / `global alias` directive must appear at top level. |
| `MH0163` | Invalid `Main` entry point signature. |
| `MH0164` | Ambiguous `Main` entry point. |
| `MH0165` | Duplicate static constructor. |
| `MH0166` | Conflicting `#pragma managed enable` vs `#pragma managed disable` across source files. |
| `MH0167` | Invalid `[module: ...]` attribute placement or declaration-only intrinsic attribute used on module. |
| `MH0170` | Extension cannot declare fields. |
| `MH0171` | Extension cannot specify a base struct/class. |
| `MH0172` | Ambiguous extension method lookup. |

### 2.4 Macro Syntax (`MH0200`–`MH0230`)
| Code | Description |
| :--- | :--- |
| `MH0200` | Invalid macro declaration syntax. |
| `MH0201` | Invalid macro pattern syntax. |
| `MH0230` | Invalid token concatenation (`##`) in macro template. |

---

## 3. Semantic & Resolution (`MH0500`–`MH0629`)

### 3.1 Lookup & Accessibility (`MH0500`–`MH0523`)
| Code | Description |
| :--- | :--- |
| `MH0500` | Unresolved type reference or unresolved lifetime. |
| `MH0501` | Ambiguous type reference across imported namespaces. |
| `MH0520` | `private` member inaccessible outside declaring type. |
| `MH0521` | `protected` member inaccessible outside declaring or derived types. |
| `MH0522` | `internal` member inaccessible across module/project boundary. |
| `MH0523` | Type inaccessible due to visibility rules. |

### 3.2 Declarations & Intrinsics (`MH0530`–`MH0543`)
| Code | Description |
| :--- | :--- |
| `MH0530` | Duplicate non-partial type declaration. |
| `MH0531` | Conflicting kinds on partial type declarations. |
| `MH0532` | Duplicate function declaration. |
| `MH0533` | Multiple partial function declarations supply a body. |
| `MH0534` | Conflicting return types on partial function declarations. |
| `MH0535` | Duplicate variable or field declaration. |
| `MH0536` | Duplicate property declaration. |
| `MH0538` | Cyclic type hierarchy. |
| `MH0539` | Inconsistent C3 linearization order across multiple bases. |
| `MH0540` | Unknown intrinsic attribute name. |
| `MH0541` | Invalid intrinsic attribute signature. |
| `MH0542` | Unknown intrinsic type name in `[IntrinsicType("...")]`. |
| `MH0543` | Duplicate intrinsic type declaration. |

### 3.3 Traits, Inheritance, Layout & Managed Isolation (`MH0550`–`MH0629`)
| Code | Description |
| :--- | :--- |
| `MH0550` | Unimplemented trait member. |
| `MH0551` | Base constructor requires explicit initializer call. |
| `MH0552` | Base initializer clause placed on ordinary non-constructor function. |
| `MH0553` | Type in base initializer clause is not a base of enclosing type. |
| `MH0554` | Duplicate base initializer. |
| `MH0555` | Non-contiguous base conversion (use dynamic trait indirection). |
| `MH0556` | Ambiguous member access across multiple sibling bases. |
| `MH0557` | Explicit trait member declared for trait not implemented by type. |
| `MH0560` | Invalid `[OperatorFunction]` signature. |
| `MH0561` | Type cannot implement both `Destructor` and `Copy`. |
| `MH0562` | Type cannot implement both `Copy` and `Move`. |
| `MH0563` | Duplicate `[OperatorFunction]` declaration for the same operator kind. |
| `MH0564` | Method overload differs solely by receiver kind. |
| `MH0565` | Conflicting trait conformances. |
| `MH0566` | Inaccessible trait conformance. |
| `MH0567` | Ambiguous trait conformance across modules. |
| `MH0568` | Inconsistent collection term count. |
| `MH0569` | Collection type missing `with(...)` contract. |
| `MH0570` | Collection type missing contract for element term count. |
| `MH0571` | Type is not iterable (`Iterable` not implemented). |
| `MH0572` | Invalid `yield` usage outside generator returning `Iterator`/`Iterable`. |
| `MH0573` | Yielded expression type does not match iterator item type. |
| `MH0574` | Struct contains inaccessible fields and cannot be piecewise initialized. |
| `MH0575` | Ambiguous module-qualified member lookup (`Mod::Member`). |
| `MH0576` | Undefined `extern using` module alias. |
| `MH0578` | Direct initializer missing required field or initializing field twice. |
| `MH0579` | `extern` function cannot declare a body. |
| `MH0580` | Unsized type used where statically sized (`Sized`) type is required. |
| `MH0581` | Generic argument does not satisfy `Sized` / `Unsized` constraint. |
| `MH0582` | Derived type inherits multiple unsized bases or adds fields after unsized base. |
| `MH0583` | Invalid trait or `dyn` usage. |
| `MH0587` | Cannot call method requiring `this`-dependent generic parameter on trait object. |
| `MH0589` | Type does not support `new` object creation (`New` / `ManagedNew` missing). |
| `MH0590` | Generic constraint violation. |
| `MH0591` | No matching allocation operator overload for supplied arguments. |
| `MH0592` | Alias type (`&T` / `*T`) not allowed outside local variables. |
| `MH0593` | Alias type cannot be an `extension` target type. |
| `MH0594` | Derived subclass adding fields must override base method returning `Self`. |
| `MH0595` | Invalid `override` / `virtual` / `derived` inheritance usage. |
| `MH0596` | Invalid literal conversion function signature. |
| `MH0597` | Invalid `const` / generic constraint or literal evaluation rule. |
| `MH0598` | Invalid `where` constraint target. |
| `MH0599` | Invalid `any` generic parameter usage. |
| `MH0600` | Macro recursion limit exceeded / variadic pack index error. |
| `MH0601` | No matching macro arm / variadic field name conflict. |
| `MH0602` | Unresolved macro `$name`. |
| `MH0603` | Invalid macro invocation context. |
| `MH0604` | Circular macro dependency cycle. |
| `MH0605` | Non-exhaustive `match` expression. |
| `MH0606` | Match attempted on untagged union without discriminant. |
| `MH0607` | Invalid pattern for sum/union type. |
| `MH0608` | Untagged method mismatch on untagged union. |
| `MH0609` | Direct variant method invocation on union without matching. |
| `MH0610` | Untagged-defined type used in tagged context. |
| `MH0611` | Expression type is not callable. |
| `MH0612` | Union variant requires explicit assignment/payload handling. |
| `MH0613` | Invalid `Self` type usage. |
| `MH0614` | Abstract associated type alias declared outside a trait. |
| `MH0615` | Associated type bound violation. |
| `MH0616` | Associated type signature mismatch. |
| `MH0617` | Ambiguous associated type lookup. |
| `MH0618` | Invalid associated type projection. |
| `MH0619` | Class declared without required `[IntrinsicType("Object")]` / `[IntrinsicType("Class")]`. |
| `MH0620` | Invalid cross-kind inheritance (only `Struct : Object` intrinsic exception is allowed). |
| `MH0621` | Generic constraint type category violation (`Struct` / `Class` / `Managed` / `Unmanaged`). |
| `MH0622` | Untagged `managed union` is disallowed. |
| `MH0623` | Unmanaged type cannot contain a managed field. |
| `MH0624` | Managed type cannot be coerced/cast into an unmanaged trait reference. |
| `MH0625` | `ManagedReference` (`ref T`) is stack-only and cannot be stored in fields or globals. |
| `MH0626` | Managed type cannot contain an unsized field. |
| `MH0627` | Cannot invoke a generic method on a dynamically dispatched trait object (per-call-site ban). |
| `MH0628` | Invalid `[CallingConvention]` attribute, ABI restriction (instance/generics/managed type on foreign ABI `C`, `StdCall`, `FastCall`, `SysV64`, `Win64`, `VectorCall`). |
| `MH0629` | Invalid `[Export]` attribute (non-top-level, visibility modifier, `extern`/`intrinsic`/bodyless, receiver/generics, duplicate exported name). |
| `MH0630` | Brace initialization without `new` targets a non-variant or non-struct enum variant. |

---

## 4. Ownership, Lifetimes & Control Flow (`MH1000`–`MH1011`)

| Code | Description |
| :--- | :--- |
| `MH1000` | Use of uninitialized value. |
| `MH1001` | Use after move. |
| `MH1002` | Use of possibly uninitialized value. |
| `MH1003` | Borrow conflict (mutable/shared loan violation). |
| `MH1004` | Borrow or capture escapes local storage. |
| `MH1005` | Cannot copy a move-only value through an alias/reference. |
| `MH1006` | Partial move disallowed on type with explicit `Move` or `Destructor`. |
| `MH1007` | Cannot move a partially moved value. |
| `MH1008` | Borrow escapes temporary lifetime. |
| `MH1009` | Lifetime constraint mismatch. |
| `MH1010` | Missing return on reachable path in non-unit function. |
| `MH1011` | Diverging function must declare `Never` return type. |

---

## 5. Constant Evaluation (`MH1500`–`MH1501`)

| Code | Description |
| :--- | :--- |
| `MH1500` | Division or remainder by zero in `const` expression. |
| `MH1501` | Invalid / non-constant expression in `const` context. |

---

## 6. Expression Typing, Safety & Managed Boundaries (`MH2001`–`MH2047`)

| Code | Description |
| :--- | :--- |
| `MH2001` | Binary operator type mismatch. |
| `MH2002` | Unary operator type mismatch. |
| `MH2003` | Assignment type mismatch. |
| `MH2004` | Argument type mismatch. |
| `MH2005` | Argument count mismatch. |
| `MH2006` | Return type mismatch. |
| `MH2007` | Condition expression must evaluate to `Bool`. |
| `MH2008` | Cannot infer variable type. |
| `MH2009` | Cannot assign to non-L-value. |
| `MH2010` | Tuple destructuring mismatch. |
| `MH2011` | Conflicting `if-else` branch types (exact match required). |
| `MH2012` | Conflicting return types. |
| `MH2013` | Ambiguous literal conversion. |
| `MH2014` | Member not found on type. |
| `MH2015` | Cannot infer lambda parameter type. |
| `MH2016` | Lambda block body requires explicit `return`. |
| `MH2017` | Name not found in scope. |
| `MH2019` | Cannot access instance member through type name. |
| `MH2020` | Cannot access static member through instance reference. |
| `MH2027` | Invalid receiver for by-reference `this` (`this&` / `this mut&`). |
| `MH2030` | Type is not throwable. |
| `MH2031` | Bare `throw` used outside `catch` block. |
| `MH2032` | Thrown value must be passed by value or moved. |
| `MH2033` | Control flow cannot leave `finally` block. |
| `MH2038` | Cannot mutate immutable (`let` / `readonly`) binding or field. |
| `MH2039` | Expression typing / overload error. |
| `MH2040` | `unsafeonly` operation used outside an `unsafe` context. |
| `MH2041` | Invalid expression / operator usage. |
| `MH2042` | Invalid literal generic argument. |
| `MH2043` | Invalid generic argument or type substitution. |
| `MH2044` | Generic arity mismatch. |
| `MH2045` | Invalid explicit cast (`as`). |
| `MH2046` | No matching generic indexer (`GenericGet` / `GenericGetMut` / `GenericSet`). |
| `MH2047` | Managed type, boxing upcast, or instantiation disallowed when `AllowManaged = false` / `#pragma managed disable`. |

---

## 7. Warnings (`MH3001`–`MH3005`)

| Code | Description |
| :--- | :--- |
| `MH3001` | Literal integer constant overflows destination type range. |
| `MH3002` | Division by zero detected in non-const expression (deferred to runtime). |
| `MH3003` | Redundant `managed` modifier on `class` (classes are always managed). |
| `MH3004` | Unreachable / dead code. |
| `MH3005` | Unused local variable (excluding `_`-prefixed names). |

---

## 8. Editor Hints (`MH4001`–`MH4003`)

Emitted with `Hint` severity (LSP severity `4`, `DiagnosticTag.Unnecessary`); omitted from CLI text/pretty output.

| Code | Description |
| :--- | :--- |
| `MH4001` | Unused parameter can be removed (excluding `_`-prefixed, receiver, `[Export]`, override, and trait methods). |
| `MH4002` | Unnecessary pure initialization overwritten before read. |
| `MH4003` | Name can be simplified (redundant namespace qualifier prefix in expression or type position). |

---

## 9. Pipeline & Driver (`MH9000`–`MH9001`)

| Code | Description |
| :--- | :--- |
| `MH9000` | Lowering / code-generation pipeline not implemented yet. |
| `MH9001` | Batch / LSP file analysis error. |
