# Maho Language Theory: Current Front End

This note specifies the source language accepted by the current Maho front end and the semantic facts it resolves today. It describes the implementation as it exists now, rather than a proposal for the eventual language.

The front end has three relevant stages:

1. The lexer turns source characters into tokens and preserves whitespace as trivia.
2. The parser produces a source-oriented syntax tree, recovering with diagnostics where it can.
3. Resolution discovers symbols and records unambiguous references in `ResolvedTree`.

Later stages such as compiler-recognized primitive types, generic-value evaluation, type checking, overload selection, and code generation are intentionally outside this document's guaranteed semantics.

## Notation

The grammar uses an EBNF-style notation:

```text
A ::= B C        A consists of B followed by C
A | B            alternative forms
[ A ]            optional A
{ A }            zero or more A
A { "," A } [","]
                 a comma-separated list with an optional trailing comma
"token"          an exact source spelling
identifier        a lexical token class
```

`ε` denotes the empty sequence. Productions are descriptive: the parser also has error recovery, and a recovered tree can contain missing tokens or expressions that the ideal grammar does not show.

## 1. Lexical grammar

### 1.1 Trivia

Whitespace is not discarded. It is attached to the neighbouring tokens as leading or trailing trivia.

```text
space       ::= " " { " " }
tab         ::= "\t" { "\t" }
line-break  ::= "\n"
trivia      ::= space | tab | line-break
```

### 1.2 Identifiers and literals

The regular-expression notation below is an implementation-level approximation of the .NET character predicates used by the lexer.

```text
identifier       ::= <ID_Start | '_'> <ID_Continue>*
suffix           ::= <ID_Start | '_'> <ID_Continue>*
dec-digits       ::= [0-9][0-9_]*
bin-digits       ::= [01][01_]*
hex-digits       ::= [0-9a-fA-F][0-9a-fA-F_]*
exponent         ::= [eE] [+-]? dec-digits
integer          ::= ( "0" [bB] bin-digits | "0" [xX] hex-digits | dec-digits )
float            ::= ( dec-digits \. dec-digits? | \. dec-digits ) exponent? | dec-digits exponent
suffixed-integer ::= integer suffix
suffixed-float   ::= float suffix
char             ::= ' ( escaped-char | non-quote-non-newline )* '
suffixed-char    ::= char suffix
string           ::= " ( escaped-char | non-quote-non-newline )* "
suffixed-string  ::= string suffix
escaped-char     ::= "\\" any-non-newline-character
```

Notes:

- Identifiers and suffixes conform to Unicode Standard Annex #31 (UAX #31): starting characters include Unicode categories `Lu`, `Ll`, `Lt`, `Lm`, `Lo`, `Nl`, and connector punctuation `_` (`Pc`); continuation characters additionally include `Nd` (decimal digits), `Mn` (non-spacing marks), `Mc` (spacing combining marks), and `Cf` (formatting characters).
- Numeric literals support decimal, binary (`0b`, `0B`), and hexadecimal (`0x`, `0X`) forms.
- Underscores (`_`) are supported as digit separators in binary, hexadecimal, decimal, and scientific notation literals.
- Floating-point literals support scientific notation using `e` or `E` with an optional `+` or `-` sign.
- Suffixes follow standard identifier rules and must be attached immediately after the last digit or quote without intervening whitespace. Suffixes are classified as dedicated token kinds (`SuffixedInteger`, `SuffixedFloat`, `SuffixedChar`, `SuffixedString`) whose semantic meaning is recognized in later resolution passes and operator overloads.
- A sign (`+` or `-` before a number) is parsed as an operator.
- Strings and characters cannot cross a line break. Escapes are scanned as two source characters; escape interpretation is deferred.
- A character literal is diagnosed unless it contains exactly one logical character, where an escape sequence counts as one logical character.
- An unrecognized character produces a lexer diagnostic and a `BadToken`; the parser filters bad tokens before parsing.

### 1.3 Contextual words

All words lex as `identifier` tokens. The lexer additionally classifies the following exact spellings, and the parser consults that classification only where the grammar gives a word special meaning.

```text
control        if else while return goto
declarations   using namespace attribute struct class enum union trait func delegate
accessors      get set
construction   new put with
modifiers      public private internal protected sealed virtual extern
               static const partial unsafe intrinsic global
generic        where int float
other          for var dyn
```

Consequently, these are contextual keywords rather than a separate lexical token class. For example, `int` is still an identifier token and is special only in a generic-parameter value-kind position.

### 1.4 Punctuation and operators

The lexer emits individual punctuation tokens for the following source characters:

```text
!  "  #  %  &  '  (  )  *  +  ,  -  .  /  :  ;  <  =  >  ?
@  [  \  ]  ^  `  {  }  ~
```

The parser's operator trie recognizes these adjacent token sequences:

```text
==  !=  <<  >>  <<<  <=  >=  &&  ||
+  -  *  /  %  &  <  >  ?  =
```

Only entries in the Pratt precedence table have expression semantics. The accepted expression operators are stated precisely in [section 4](#4-expressions-and-precedence).

## 2. Shared list and name productions

Except for variable declarators, every comma-separated production below permits a trailing comma. The syntax tree preserves every comma through `SeparatedSyntaxList<T>`.

```text
name                    ::= identifier | qualified-name | generic-name
simple-name             ::= identifier
qualified-name          ::= name-part { "." name-part }
name-part               ::= identifier | generic-name

attribute-lists         ::= { attribute-list }
attribute-list          ::= "[" attribute { "," attribute } [","] "]"
attribute               ::= qualified-name [ "(" argument-list ")" ]

modifier                ::= "public" | "private" | "internal" | "protected"
                          | "sealed" | "virtual" | "extern" | "static"
                          | "const" | "partial" | "unsafe" | "global"
                          | "intrinsic"
modifiers               ::= { modifier }
```

The parser records modifier tokens but does not yet validate whether every modifier is legal on every declaration kind. `intrinsic` is recognized as a modifier only when its surrounding tokens make it an attribute-declaration modifier.

## 3. Declarations and types

### 3.1 Compilation units and directives

```text
compilation-unit        ::= { pragma-directive } { top-level } EOF
pragma-directive        ::= "#" "pragma" "toplevel" ( "enable" | "disable" )
```

The parser recognizes a more permissive four-identifier directive shape and diagnoses noncanonical spellings. `#pragma toplevel enable` enables top-level statements for that compilation unit; `disable` turns that mode off again.

### 3.2 Namespaces, aliases, and top-level members

```text
top-level               ::= alias-declaration
                          | namespace-declaration
                          | top-level-declaration
                          | top-level-statement

namespace-declaration   ::= "namespace" qualified-name ( ";" | "{" { top-level } "}" )

alias-declaration       ::= "using" declaration-name { type-constraint-clause }
                          "=" type ";"

top-level-declaration   ::= attribute-lists modifiers
                          ( type-declaration | function-declaration | variable-declaration ";" )
                          | top-level-block

top-level-block         ::= [ "global" | "const" ] "{" { top-level } "}"
```

### 3.3 Generic declarations

```text
declaration-name        ::= identifier [ generic-parameter-clause ]
                          | qualified declaration-name

generic-parameter-clause ::= "<" generic-parameter
                             { "," generic-parameter } [","] ">"

generic-parameter       ::= identifier [ "..." ] [ ":" generic-value-kind ]
generic-value-kind      ::= "int" | "float" | "const"

type-constraint-clause  ::= "where" identifier ":" type
                             { "," type } [","]
```

The generic parameter forms mean:

| Form | Current syntax meaning |
| --- | --- |
| `T` | A type-valued generic parameter. |
| `N: int` | A compile-time integer-valued parameter. |
| `F: float` | A compile-time floating-point-valued parameter. |
| `C: const` | A compile-time value of any literal category. |
| `Rest...` | A variadic generic parameter. |

`where N : Std.Int32` is syntactically legal even when `N` is non-type. The current resolver records the reference to `N` and resolves `Std.Int32`; it does not yet interpret the constraint as a compile-time value-type check.

### 3.4 Type syntax and generic application

```text
type                    ::= [ prefix-type-modifier ] primary-type { postfix-type-modifier } [ "." type ]
                          | function-type
                          | delegate-type
prefix-type-modifier    ::= [ "mut" ] ( "&" | "*" )
primary-type            ::= identifier [ generic-argument-clause ] [ uniform-tuple-suffix ]
                          | tuple-type
function-type           ::= "func" "(" parameter-type-list ")" "->" type
delegate-type           ::= "delegate" "(" parameter-type-list ")" "->" type
parameter-type-list     ::= [ parameter-type { "," parameter-type } [","] ]
parameter-type          ::= type [ identifier ]
tuple-type              ::= "(" tuple-type-element { "," tuple-type-element } [","] ")"
tuple-type-element      ::= type [ identifier ]
uniform-tuple-suffix    ::= "(" identifier { "," identifier } [","] ")"
postfix-type-modifier   ::= array-modifier | span-modifier | "?" | "*" | "&" | "mut*" | "mut&"
span-modifier           ::= "[" "&" "]"
array-modifier          ::= "[" [ expression ] "]"

generic-argument-clause ::= "<" generic-argument
                             { "," generic-argument } [","] ">"
generic-argument        ::= type | literal | identifier
literal                 ::= integer | float | char | string
```

The final `identifier` alternative is deliberately represented as a deferred named-expression generic argument, rather than immediately as a type. Once the generic target is known, the resolver treats it as:

- a type reference when the corresponding parameter is type-valued;
- a named expression when the parameter is non-type;
- unresolved/deferred when the target or parameter position is not known.

This permits both `MyType<Int32, 100>` and `MyType<Int32, count>` without prematurely imposing compile-time-value rules.

### 3.5 Types, functions, variables, and properties

```text
type-declaration        ::= type-keyword declaration-name [ type-base-clause ]
                          { type-constraint-clause } type-body
type-keyword            ::= "attribute" | "class" | "struct" | "trait"
                          | "enum" | "union"
type-base-clause        ::= ":" type { "," type } [","]
type-body               ::= ";" | "{" { member } "}"

function-declaration    ::= modifiers "func" declaration-name [ generic-parameter-clause ]
                          "(" parameter-list ")" modifiers [ "->" type ] modifiers
                          { type-constraint-clause } function-body
parameter-list          ::= [ parameter { "," parameter } [","] ]
parameter               ::= receiver-parameter
                          | { attribute-list } modifiers type declaration-name [ "=" expression ]
receiver-parameter      ::= [ "mut" ] ( "&" | "*" ) "this"
                          | "this" [ ( "&" | "*" | "mut&" | "mut*" ) ]
function-body           ::= ";" | "{" { local } "}" | "=>" expression ";"

variable-declaration    ::= type variable-declarator
                          { "," variable-declarator }
variable-declarator     ::= declaration-name [ "=" expression ]
```

The final comma is intentionally **not** legal in `variable-declaration`; `Int32 a,;` is diagnosed. It is legal in the other separated lists above, for example `func F(Int32 a, Int32 b,) -> void`.

Function declarations in Maho strictly use the `func` keyword with a trailing return type `-> type`. If the trailing return type is omitted, it defaults to `void`. Legacy C-style function declarations are not supported and parse as syntax errors. Both pre-modifiers (before `func`) and post-modifiers (after the parameter list and return type) are parsed, with semantic analysis validating their applicability.

Within a type body, the parser distinguishes fields, functions, nested types, member blocks, and properties:

```text
member                  ::= attribute-lists modifiers
                          ( type-declaration | function-declaration
                          | variable-declaration ";" | property-declaration
                          | member-block )
member-block            ::= [ "const" ] "{" { member } "}"
property-declaration    ::= type declaration-name property-accessor-list
property-accessor-list  ::= "{" { property-accessor } "}"
property-accessor       ::= attribute-lists modifiers ( "get" | "set" ) function-body
```

The same broad declaration shapes can appear locally, where they create a local type, local function, or local variable declaration.

## 4. Expressions and precedence

Expressions are parsed with a Pratt parser. The concrete binding powers, from highest to lowest, are:

| Binding power | Operators | Associativity / role |
| ---: | --- | --- |
| 70 | unary `+`, unary `-`, binary `+`, binary `-` | prefix and infix |
| 60 | `*`, `/`, `%` | infix |
| 45 | `as` | infix |
| 40 | `<`, `<=`, `>`, `>=` | infix |
| 35 | `==`, `!=` | infix |
| 25 | `&&` | infix |
| 20 | `||` | infix |
| 9/10 | `=` | assignment node; intended right-associative entry |

Calls, indexing, and member access are parsed as continuations after a primary expression and can chain.

```text
expression              ::= prefix-expression { continuation | infix-operator expression }
prefix-expression       ::= ( "+" | "-" ) expression | primary-expression
continuation            ::= "(" argument-list ")"
                          | "[" expression "]"
                          | "." identifier

primary-expression      ::= literal
                          | named-expression
                          | "(" expression ")"
                          | tuple-expression
                          | lambda-expression
                          | if-expression
                          | block-expression
                          | collection-expression
                          | creation-expression

tuple-expression        ::= "(" expression "," expression { "," expression } [","] ")"
named-expression        ::= identifier [ ( "::" | ε ) generic-argument-clause ]
lambda-expression       ::= lambda-parameters [ "->" type ] "=>" ( expression | lambda-block-body )
lambda-parameters       ::= identifier
                          | "(" [ lambda-parameter { "," lambda-parameter } [","] ] ")"
lambda-parameter        ::= [ type ] identifier
lambda-block-body       ::= "{" { local } "}"
if-expression           ::= "if" "(" expression ")" expression
                          [ "else" expression ]
block-expression        ::= "{" { local } [ expression ] "}"
collection-expression   ::= "[" expression-list "]" [ "with" "(" argument-list ")" ]
creation-expression     ::= ( "new" | "put" ) type "(" argument-list ")" [ object-with-clause ]
                          | ( "new" | "put" ) type array-modifier
                            [ type-initializer ] [ object-with-clause ]
object-with-clause      ::= "with" type-initializer
type-initializer        ::= "{" expression-list "}"
expression-list         ::= [ expression { "," expression } [","] ]
argument-list           ::= [ argument { "," argument } [","] ]
argument                ::= expression | identifier ":" expression
```

Casting uses the explicit binary `as` expression (`expr as Type`), eliminating prefix-cast ambiguities. Type modifiers bind tighter than expression operators in declaration contexts; standalone constructs like `A * B;` or `A & B;` are parsed directly and unambiguously as variable declarations, while parenthesization `(A * B);` provides the expression-statement escape hatch. Similarly, generic forms like `A<B> C;` are unambiguously recognized as declarations in statement context.

In expression contexts, generic application versus relational comparisons is disambiguated cleanly:
- `A<B>(x)` and `A<B>(x, y)` parse as binary comparison expressions (`(A < B) > (x)`).
- `A<B, C>(x)` and `A<B>(p: x)` parse as call expressions on generic names because multiple generic arguments or named argument syntax (`p: x`) distinguish them syntactically from binary expressions.
- `A::<B>(x)` and `A::<B>` support the explicit turbofish `::` operator on named expressions for disambiguating generic specialization on functions, variables, and instances.

Tuple types and declarations support extended forms:
- `(Type a, Type2 b, Type3 c) var;`: tuple types with explicit element names.
- `(Type a, Type2 b, Type3 c) = expr;`: tuple destructuring variable declarations with individual types per element, allowing heterogeneous types and implicit conversions.
- `Type (a, b, c) var;`: uniform tuple types where elements share a single base type, as well as `Type (a, b, c) = expr;` for uniform tuple destructuring variable declarations.
In statement context, a construct beginning with `[` disambiguates between attribute annotations and expressions by looking at the token following the closing `]` of the bracket list (or after the last list when chained, e.g. `[][]`):
- It parses as attribute annotation(s) if followed by an identifier (e.g. `[attr] ident`, `[] ident`, `[][] ident`), modifier, declaration keyword, or `{` (e.g. `[attr] { }`, `[] { }` on an attributed block statement, since type initializers require `with`). Note that `[] ident` parses as an empty attribute annotation on that identifier rather than an expression, because `[] ident` is nonsense syntax in expressions.
- It parses as an expression if followed by a semicolon `;` (e.g. `[x];`, `[];`, `[1, 2, 3];`), dot `.`, operator (`+`, `-`, `=`, `as`, etc.), or indexer (e.g. `[1, 2][0];`, `[][];`).
- An unclosed `[` where `]` is not found at the top nested level reports a syntax error.

## 5. Statements and placement

```text
top-level-statement     ::= expression ";" | ";" | return-statement
                          | if-statement | while-statement | label | goto-statement
local                   ::= local-declaration | local-statement
local-statement         ::= expression ";" | ";" | return-statement
                          | if-statement | while-statement | label | goto-statement
                          | "{" { local } "}"

return-statement        ::= "return" [ expression ] ";"
if-statement            ::= "if" "(" [ variable-declaration ";" ] expression ")" statement [ "else" statement ]
while-statement         ::= "while" "(" [ variable-declaration ";" ] expression ")" statement
label                   ::= identifier ":"
goto-statement          ::= "goto" identifier ";"
```

`statement` is the top-level or local form appropriate to its enclosing production. Top-level statements require `#pragma toplevel enable`; the parser still creates nodes without the pragma but reports `MH0011`.

## 6. Current resolution semantics

Resolution runs only after all compilation units form one unified `SyntaxTree`. It executes through a multi-pass pipeline managed by `Resolver`.

### 6.1 Symbol discovery pass (`SymbolDiscoveryPass`)

The discovery pass creates scopes and symbols before resolving declaration-owned references:

- Discovers namespaces and constructs a hierarchical `NamespaceTrieNode` for qualified paths;
- Discovers top-level types, nested types, local types, aliases, functions (`func`), methods, properties, fields, globals, parameters, locals, and labels;
- Resolves modifier flags onto symbols, including `TypeFlags.Partial` and `FunctionFlags.Partial`;
- Constructs child scopes for every generic owner, type, function, method, accessor body, and local block;
- Allocates `GenericParameterSymbol` instances for every declared generic parameter;
- Registers every variable declarator separately, including multiple declarators in one declaration statement;
- Traverses lambda expressions (`LambdaExpression`), allocating lexical scopes and parameter symbols for lambda parameters (`LambdaParameterSyntax`) and nested local declarations inside lambda block bodies;
- Registers labels before expression resolution, so forward `goto` references can bind.

If a compilation unit opts into top-level statements, discovery creates a synthetic `Main` function and scope. Ordinary top-level variables in that unit become locals of `Main`. A top-level block with the `global` modifier (`global { ... }`) is handled specially: its variable declarations bypass that synthetic scope and become global variables.

Namespaces and type declarations retain their containing namespace. Functions, methods, and lambdas retain child scopes for parameters and bodies. Local blocks receive nested scopes.

### 6.2 Intrinsic discovery pass & type hierarchy (`IntrinsicDiscoveryPass`)

Maho establishes an intrinsic type hierarchy with topological memory layout verification and implicit struct deriving:

- **Root Hierarchy (`Object`, `Struct : Object`, `Class : Object`)**: When classes are declared, `[IntrinsicType("Object")]` and `[IntrinsicType("Class")]` (with `Class : Object`) are required (`MH0619`). All structs implicitly derive from `Struct` (and `Struct : Object` is the sole intrinsic cross-kind inheritance exception; `MH0620`). In unmanaged-only compilations with no classes, `Object`/`Class` may be omitted.
- **Managed vs. Unmanaged Isolation**: Value types default to unmanaged (`Unmanaged`); `managed struct`, `managed enum` (including payload-less), `managed union` (tagged only; `MH0622`), `managed trait`, and `class` are GC-tracked (`Managed`). `AllowManaged` defaults to `true` (static analysis omits the GC runtime if unused); `AllowManaged = false` or `#pragma managed disable` enforces unmanaged-only boundaries up front (`MH2047`). `ManagedReference` (`ref T`) is stack-only (`MH0625`).
- **Unit (`Unit`)**: Marked with `[IntrinsicType("Unit")]`, deriving from `Struct` as a compiler-known 0-layout type with zero instance fields.
- **Function Pointers (`Std.Function`)**: Marked with `[IntrinsicType("Function")]`, deriving from `Struct` and implementing `Callable`, `CallableMut`, and `CallableOnce`.
  - `Std.Function<TReturn, TParams...>` ABI: exactly 1 instance field: `nuint` (function code address).
- **Lazy Intrinsic Requirement (`MH0021`)**: Compiler intrinsics are lazily required. Minimal compilations that do not use functions or structs do not fail intrinsic verification; `MH0021` is reported only when source code uses a syntactic construct whose backing intrinsic type was not declared.

### 6.3 Declaration-resolution pass (`DeclarationResolutionPass`)

The declaration pass records successful, unambiguous references in `ResolvedTree` and enforces semantic declaration invariants:

- **Type Reference Binding**: Resolves type base clauses, declared types, parameter types, return types, property types, field types, variable types, attribute names, and generic constraint types. Modified and compound syntax types are represented as first-class structural semantic types: pointers (`T*`), references (`T&`), unsized spans (`T[]`), fixed-size arrays (`T[n]`), optionals (`T?`), and tuples (`(T1, T2)` / `T (a, b)`).
- **Function Types**: Binds `FunctionTypeSyntax` (`func(...) -> R`) to `Std.Function<TReturn, TParams...>`.
- **Unified Function Typing**: Assigns first-class `Std.Function` types to all functions and methods (with explicit receiver parameters as parameter 0 for instance methods). Functions implement `Callable`, `CallableMut`, and `CallableOnce`, while bound method values synthesize anonymous closure structs.
- **Non-Partial Duplicate Type Declarations (`MH0530`)**: Detects duplicate type declarations sharing the same containing scope, name, and generic arity. If any declaration is non-partial, reports `MH0530` with primary and secondary labels.
- **Partial Type Canonical Merging**: Merges multiple partial declarations in the same scope into a canonical symbol, verifying kind consistency (`MH0531`).
- **Partial Function Declarations (`MH0532`, `MH0533`, `MH0534`)**: Permits bodyless partial declarations, enforces that at most one declaration contains an implementation body (`MH0533`), matches signatures, and verifies return type consistency (`MH0534`).
- **Duplicate Variables & Fields (`MH0535`)**: Detects duplicate global variables in the same namespace and duplicate fields within types.
- **Duplicate Properties (`MH0536`)**: Detects duplicate properties in the same enclosing type.
- **Cyclic Type Hierarchies (`MH0538`)**: Detects inheritance cycles via depth-first search.
- **Ambiguous Type References (`MH0501`)**: Emits `MH0501` when an unqualified type reference matches multiple candidate types from different namespaces.
- **Copy / Move / Destructor Exclusivity (`MH0243`, `MH0244`)**: Types implementing `Destructor` must use move semantics; types cannot implement both `Copy` and `Move`.
- **Aliases**: Resolves alias targets and unwraps alias chains.
- **Labels & Gotos**: Binds `goto` statements to labels within the same containing function.

### 6.4 Expression-resolution pass (`ExpressionResolutionPass`)

The expression pass resolves types, operators, and control-flow invariants:

- **Sequential Eager Collapsing with Retroactive Literal Resolution**:
  - Literals do not possess a fixed compile-time type upfront. Unadorned literals evaluate to unconstrained literal types (`Int`, `Float`, `Str`, `Char`).
  - Canonical booleans (`true`, `false`) resolve directly to canonical `bool`.
  - When an uncollapsed literal encounters a concrete target type (via assignment, variable typing, function argument, or mixed binary operator), the target type eagerly collapses the literal and retroactively propagates down its expression tree, re-resolving operators and member accesses against the target type.
  - Unconstrained literals at scope end collapse to default intrinsic types (`Int32`, `Float64`, `String`, `Char`).
- **Zero Frontend Constant Folding**: The frontend preserves operator calls without constant folding, allowing the backend to fold expressions with full semantic layout knowledge.
- **Lambda Expressions & Closures**:
  - Non-capturing lambdas evaluate to `Std.Function<TReturn, TParams...>`.
  - Capturing lambdas synthesize anonymous closure structs (`__Closure_N : Struct, Move`) implementing `Callable`, `CallableMut`, and/or `CallableOnce`.
  - Block bodies strictly require an explicit `return` statement; trailing expressions are rejected with `MH2016`.
  - Bidirectional contextual typing infers parameter types when assigned to typed variables or passed as function arguments; un-inferrable parameters emit `MH2015`.
- **Operator Overload Resolution**: Operators resolve to explicit trait implementations on operand types (`MH2001`, `MH2002`).
- **Finalized Frontend Directives & ABI Rules**:
  - `global using` and `global alias` apply compilation-wide (must be top-level; `MH0162`).
  - `[module: Attribute(...)]` attaches metadata to the entire module (`MH0163`).
  - Instance fields follow binding mutability (`let` vs `let mut`); `readonly` marks instance fields always immutable.
  - `[CallingConvention(CallingAbi.*)]` (`MH0628`) and `[Export]` (`MH0629`) enforce ABI boundaries: foreign ABIs (`C`, `StdCall`, `FastCall`, `SysV64`, `Win64`, `VectorCall`) forbid `this` receivers, generics, and managed parameter/return types on `extern`/`[Export]` declarations (raw `T*` pointers are allowed). `CallingAbi.Maho` permits managed types when `AllowManaged` is enabled.
  - Generic methods on dynamically dispatched trait objects are rejected per call site (`MH0627`). Allocation operators (`New` / `ManagedNew`) forbid type generic parameters (lifetime generics are permitted).
- **Branch Type Consistency (`MH2011`)**: Conditional `if-else` branches require exact type equality without implicit widening.

## 7. Worked accepted examples

```maho
#pragma toplevel enable

namespace Std
{
    public struct Int32;
}

using Counted<T, N: int,> where T : Constraint = Namespace.Box<T, N>;

global
{
    Std.Int32 globalCount = 0;
}

public struct Example<T, N: int, Rest...,> : Base<T,>
    where T : Constraint,
{
    public func Function(Std.Int32 first, Std.Int32 second,) -> void
    {
    again:
        Call(first, second,);
        new Std.Int32[] { first, second, };
        goto again;
    }
}

func Add(Std.Int32 a, Std.Int32 b) -> Std.Int32 => a + b;

func(Std.Int32, Std.Int32) -> Std.Int32 addPtr = Add;

Example<Std.Int32, 100,> value;
```

This example demonstrates syntactically legal trailing commas, a global-modified top-level block, a non-type generic parameter, a literal generic argument, a variadic parameter, an alias, and label/goto binding. It does **not** imply that `100` is already evaluated or checked against a compiler-recognized `int` type.
