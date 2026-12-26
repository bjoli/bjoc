# Resolve once: carrying the checker's resolutions to to-ir and emit

Status: closed, 2026-12-15. Part 3 is built (cc19a11, ca7cea4: the signature
recipes, without the token caches). Part 1 was tried and dropped, at about 1%.
Parts 2 and 4 are not planned. See "After review" at the end.

Measurements are from
2026-12-15, bjoc at 31ecb6c.

## Background

- **bjoc** is the compiler for Bjolang, a Lisp-syntax, statically typed
  (Hindley-Milner with traits) language that compiles to .NET IL. bjoc is
  written in Bjolang and compiles itself.
- **Pipeline, per file:** parse → env (imports) → check (type inference,
  produces a typed tree, `TypedExpr`) → inline (trait-method and inline
  template splicing) → mono (monomorphisation) → about 15 smaller passes on
  the typed tree → **to-ir** (typed tree → `IrExpr`, a lower-level tree with
  .NET types) → spill, tidy, slots → **emit** (IR → ECMA-335 metadata and IL,
  written with `System.Reflection.Metadata`).
- **Goal:** 10,000 lines/s for a single file in a warm process (a compile
  server, or a batch of files). The benchmark file
  (`TestFiles/199_mutable_collections.bjo`, 650 lines) should take 65 ms;
  it takes ~117 ms now.
- **Rule for every change:** output stays byte-identical (the compiler's
  own self-build and the IL of 649 test programs are compared with the
  previous commit), and the compiler stays deterministic: a file compiles
  to the same bytes alone, in a batch, and in a long-lived server.

### Where a warm file's time goes

CPU profile, 40 warm compiles of the benchmark file, per file:

| phase | ms | what dominates |
|---|---|---|
| inline | ~28 | re-type-checking each spliced template copy (13.4) |
| emit | ~24 | member and type tokens (~9), IR rework (4), branch layout (3), metadata writing (2) |
| to-ir | ~22 | resolving calls and converting types (~15) |
| check | ~14 | inference itself; environments 27% |
| mono | ~8.5 | spread |
| all other phases | ~20 | each under 2.5 ms |

The profile is flat. No single change reaches 65 ms. This design addresses
the work that to-ir and emit repeat.

## The problem: the same resolution is done up to three times

1. **The checker** resolves every .NET call. For `(.Add list x)` it lists the
   public methods named `Add` on the receiver's `System.Type`, selects an
   overload from the argument types (`resolve-method-returning` →
   `select-overload`) and gets a `MethodInfo`. It then keeps only a
   *description* in the typed tree:

   ```
   DotNetMethodMetadata = { declaring-type: string, method-name: string,
                            parameter-types: HMType list, return-type: HMType,
                            static, type-arguments, outs, syntax, ... }
   ```

   The `MethodInfo` is dropped (`ResolvedCall` has no field for it).

2. **to-ir** converts the metadata's types to IR types and searches again by
   name and parameter types (`resolve-foreign-method`, reflection over the
   declaring type) to get the `MethodBase` for `IrMethod`. It likewise
   resolves calls of module functions (`resolve-module-call`: by name and
   argument IR types, to the function's entry), builtins
   (`resolve-builtin`: a runtime method chosen by reflection), operators,
   record and union methods (`data-method`) and impl members. And it
   converts every checker type it meets to an IR type (`ir-type`), on every
   node.

3. **emit** turns each `IrMethod` / `IrField` into a metadata token
   (`method-token`, `field-token`): it encodes the method's signature from
   reflection (`GetParameters`, custom modifiers), adds a MemberRef row and,
   for generic methods, a MethodSpec row. It has per-emitter caches, but
   their keys are strings built on every call (`"mr:" parent ":" name ":"
   sig-key`), and the MethodSpec blob is encoded before the cache is
   consulted.

### Census

Every resolution call of to-ir and emit was timed (without nested ones) and
keyed (declaring type, name, parameter types, ...). A key is *new* if no
compilation in the process saw it, *earlier* if only an earlier compilation
did, *again* if this compilation already did. Per warm file:

| call | calls | ms | classes |
|---|---|---|---|
| `ir-type` (checker type → IR type) | 14,480 | 4.6 | 99.5% again; 0.3 µs each |
| `method-token` (emit) | 1,193 | 6.3 | 942 again (2.8 ms), 251 earlier (3.5 ms) |
| `call-context` (per-file tables over all declarations, incl. imports) | 1 | 3–4.5 | earlier |
| `resolve-module-call` | 386 | 1.7 | 77% again |
| `resolve-builtin` | 136 | 1.3 | 68% again |
| `resolve-foreign-method` (.NET methods) | 220 | 0.9 | 75% again |
| `data-method`, `resolve-impl-member`, `resolve-operator` | ~370 | ~1 | mostly again |
| `field-token` | 99 | ~0.1 | |
| **sum** | | **~19** | nothing new |

- In a warm process **nothing is new**: every member a compile resolves,
  an earlier compile resolved too.
- Within one compile, **75–99% of the calls repeat** a key.
- The census was taken on a JIT build with the instrumentation's own key
  building in the phase; the per-call times exclude it.

## Goals and non-goals

- **Goal:** remove most of the ~19 ms per warm file (~16%) with the output
  byte-identical.
- **Goal:** resolve each .NET member once per call site (in the checker), and
  encode each member's signature facts once per process.
- **Non-goal:** `call-context` (3–4.5 ms) is rebuilt per file from all
  imported declarations. It belongs to a separate plan (typed interface files
  that summarise each imported module), and is listed only for completeness.
- **Non-goal:** changing names, the typed tree's shape beyond the call
  nodes, or the passes between check and to-ir.

## Design

Four parts, each measurable on its own, in the order proposed.

### Part 1: memoise `ir-type` per function lowering

- `ir-type c reg t` maps a checker type (`HMType`: type constructors, solved
  and unsolved type-variable cells, units, newtypes) to an `IrType`. to-ir
  calls it ~14,500 times per file, almost always on a type object it has
  already converted.
- By the time to-ir runs, every cell is solved and nothing writes cells, so
  `ir-type` is a pure function of the `HMType` object.
- **Change:** a per-module `Dictionary<HMType, IrType>` keyed by *reference*
  (`ReferenceEqualityComparer`), consulted in `irt` before `ir-type`. A
  lookup by reference costs no key building; types reached through the same
  shared object (most of them: a node's type is usually its binding's type
  object) hit.
- `irt` applies the `pinned` substitution after `ir-type`; the memo holds the
  value before it, so it is valid for every `Fx`.
- **Reach:** ≤ 4.6 ms; a reference lookup is ~20-40 ns against ~300 ns.
- **Risk:** a type object mutated after its first conversion. Checked by a
  debug mode that converts again on every hit and compares.

### Part 2: the checker records the member it selected

- `ResolvedCall` gains `rc-member: MethodBase` (or `ConstructorInfo`), the
  member `select-overload` returned.
- `DotNetMethodMetadata` and `DotNetConstructorMetadata` gain
  `member: Option<MethodBase>`. The checker fills it; metadata built from
  `import/extern` declarations, from Codegen, or read from a compiled
  module's interface file leaves it `None`.
- to-ir's `foreign-call` (and the constructor, property and indexer paths)
  use the recorded member when present: map it to its generic definition if
  the receiver's type is generic, and instantiate on the IR declaring type
  and type arguments, as `resolve-foreign-method` does for what it finds.
  When absent, they search as today.
- **Identity:** the checker selects with checker types, to-ir with IR types
  after newtype erasure and `pinned` substitution. They are meant to agree;
  part 2 starts with a check mode that does both and fails on any
  difference, run over the self-build and all test programs, before to-ir
  trusts the recorded member.
- **Reach:** `resolve-foreign-method` is 0.9 ms per warm file here; more in
  .NET-heavy files. Part 2 is mainly the foundation for part 3 (the member
  object reaches emit unchanged) and for a later, wider version that also
  records module-function, builtin and operator resolutions (~4 ms).

### Part 3: a process-wide member table for emit

- A thread-safe table (`SharedMap`, i.e. `ConcurrentDictionary`) keyed by
  the `MethodBase` / `FieldInfo` object (reference identity; the runtime
  returns one object per member per reflected type), holding what emit
  reads from reflection to encode it:
  - parameter types, return type, required and optional custom modifiers,
    calling convention, generic arity, `IsByRef` flags, parameter names
    (`method-param-names`), declaring type;
  - doc id (`doc-id-of-method`, used for the bindings log).
- Emit encodes a member's signature from the table entry instead of from
  reflection. Encoding still happens per emitted assembly, because a
  signature blob refers to the assembly's own TypeRef rows.
- The per-emitter caches are keyed by `(member object, parent IrType object,
  type-argument list)` with reference equality on the member and structural
  equality on IR types, looked up *before* any blob is encoded or any string
  key is built.
- **Reach:** the 2.8 ms of repeats goes almost entirely; of the 3.5 ms of
  first uses per file, the reflection part (`GetParameters`, modifiers,
  names). ~5 ms in all, more in files with many distinct members.

### Part 4 (later): record module-function, builtin and operator resolutions

- The checker already knows which binding a call refers to (module key and
  name, via the environment), and for builtins and operators the operand
  types. Recording a resolved reference on `TApply` / `TIdent` removes
  `resolve-module-call`, `resolve-builtin` and `resolve-operator` from
  to-ir (~4 ms).
- Deferred because these resolutions may depend on facts the checker does
  not have when it types the call: a module function's entry id is built
  from its IR parameter types, and inlining and monomorphisation create and
  rewrite calls after checking. Not yet investigated; needs its own design.

## Expected result

| part | ceiling, ms per warm file | realistic |
|---|---|---|
| 1. `ir-type` memo | 4.6 | 3–4 |
| 2. recorded .NET member | 0.9 | ~0.7 |
| 3. member table and emit caches | 6.3 | ~5 |
| 4. module calls, builtins, operators (later) | ~4 | ~3 |
| **sum** | ~16 | **~12** |

About 10% of the warm benchmark file (117 → ~105 ms). With typed inline
templates (another ~9 ms) and the per-module import summary (`call-context`
and more, ~5 ms) the three cover about a quarter of the time.

## Verification, for each part

1. Self-build with the new compiler and the previous one; outputs compared
   byte for byte.
2. IL of all 649 numbered test programs compared, written to the same
   directory by both compilers.
3. Full test suite, including the determinism test (316 files compiled
   alone, on new workers and on reused ones, must give the same bytes).
4. Timing: warm phases of the benchmark file (41 compiles in one process),
   and a self-build A/B on one core, both compilers built the same way.

## Questions for the reviewer

1. **Reference-keyed memo of `ir-type` (part 1):** is it sound to assume
   that a solved `HMType` object never changes after the checker, given
   that type cells are mutable and shared across inline copies? Is a debug
   re-check enough to find a violation, or is there a cheaper invariant?
2. **Checker vs to-ir overload choice (part 2):** the two select from
   different type representations. Are there classes of calls (newtypes
   erased to their representation, generic methods inferred from
   arguments, `params` arrays, implicit conversions, `ref` indexers) where
   they should be expected to differ, so that the recorded member must be
   adjusted rather than trusted?
3. **Member identity across compilations (part 3):** reflection returns one
   `MethodInfo` per (member, reflected type). Is reference identity a safe
   key for a process-wide table when the same method is reached through a
   base type and through a derived type (`ReflectedType` differs), and when
   assemblies are loaded into collectible load contexts that may unload?
4. **Is there a better structure?** For example, resolving members to
   integer handles in a process-wide table during checking, and making
   `IrMethod` hold the handle, so that neither to-ir nor emit ever touches
   reflection objects. What would that cost in the typed tree, the REPL and
   the language server, which keep typed trees across compiles?
5. **Ordering:** part 1 is independent and cheap. Is there a reason to do
   part 3 before part 2 (emit's caches do not need the recorded member)?

## After review (2026-12-15)

- **Identity hashes rule out the suggested tables.** `Symbol.GetHashCode` is
  `RuntimeHelpers.GetHashCode`. Requesting an identity hash for any other
  object (an `HMType`, a `MethodBase`) changes the identity hashes later
  `Symbol`s get, and with them the iteration order of every map keyed by
  `Symbol`. il-emit already avoids this (`remembered-ref` keys by metadata
  token and name, and compares objects with `eq?` inside the bucket). So
  neither `ReferenceEqualityComparer` nor `ConditionalWeakTable` can key a
  table on `HMType` or `MethodBase` without risking byte identity.
- **Part 1 as built:** a memo bound for the duration of `module-ir`,
  consulted inside `ir-type` (so resolve's own calls and recursive calls
  hit it), only for the `Cells` and `Registry` it was made for. It
  memoises `TMeta` by cell id and nullary, cell-free `TCon`s by name: no
  identity hashes. Of `irt`'s ~9,000 calls per file, 4,629 are `TMeta` and
  3,502 cell-free `TCon`s.
  - Output: self-build identical, IL of 649 programs identical; with
    `BJOC_CHECK_IR_MEMO` (convert again on every hit, compare) no stale
    entry over all 649 programs.
  - Time: to-ir per warm file 19.0 → 18.0 ms (mean of three 6-vs-41
    runs each, noise ~±1 ms); self-build 23.75 vs 23.79 s, no change.
  - So ~1 ms, not the 3-4 ms estimated: the census's per-call time was
    taken on a JIT build, and a hit still costs a parameter read, two `eq?`
    tests and a map lookup.
- **Part 3 as built (cc19a11):** signature recipes per process (bytes and
  referenced types, read from reflection once per method or field
  definition) written per assembly; per-emitter token caches keyed by
  metadata token, matching member by reference and parent, type arguments
  and type-parameter scope (`class-params`, `method-params`) structurally.
  The scope is part of the key because a type parameter in a parent is
  encoded by its position in the current method's or class's parameters.
  - Output identical (self-build, 649 programs); test task passed.
  - Time: emit per warm file 18.7 → 16.8 ms, 6.82 → 6.25 MB (6 vs 81
    compiles, three runs, one core). Wall per file within noise.
  - ~2 ms, not ~5: again about 40% of the census estimate.
- **Revised (ca7cea4):** the per-emitter token caches were removed. The
  recipes alone give the same emit time (16.8 against 16.6 ms, within
  noise; before 17.8), and the caches' key has to cover every piece of
  emitter state the encoding reads. Part 1 was dropped (~1%, for an
  unchecked invariant). Parts 2 and 4 are not planned: the census
  overstated the per-call costs by ~2.5x.
