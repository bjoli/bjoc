# Keeping checked inline copies across compilations

Status: dropped, 2026-12-15: unsound as it is. A kept copy shares its effect
cells with every place it is spliced into, so one place can overwrite the
colour of another. See compile-speed-tried.org.

Measurements are from
2026-12-15, bjoc at ca7cea4. Companion to resolve-once-design.md.

## Background

- **bjoc** compiles Bjolang (Lisp syntax, Hindley-Milner with traits) to
  .NET IL, and is written in Bjolang.
- **Target:** 10,000 lines/s for a single file in a warm process (a compile
  server or a batch). The benchmark, `TestFiles/199_mutable_collections.bjo`
  (650 lines), takes ~117 ms per warm compile (~97 ms steady state); the
  target is 65 ms.
- **Rules:** output stays byte-identical to the previous commit (self-build
  and the IL of 649 test programs are compared), and compilation is
  deterministic: a file compiles to the same bytes alone, in a batch, and in
  a long-lived server (a test checks 316 files all three ways).

### Where inlining's time goes

- **Inline templates** are bodies of trait methods and inline functions,
  published as untyped syntax. At each call site, `copy-at`
  (src/trait-inline.bjo) splices a copy of the body, and `check-copy`
  type-checks that copy at the call's argument types with the full checker
  (`freshen`, `infer`, `unify`, `solve-pending`).
- **Per warm file:** 299 splices.
  - 184 reuse a copy already checked in this compilation, renamed (`renamed`,
    ~5 µs each).
  - 115 are checked: 85 at ground types and kept, 30 not ground.
  - `check-copy` costs 13.4 ms per warm file (`infer` 8.0, `freshen` 2.3,
    `settle-pending` 1.5, `add-local-binding` 0.8), about 11% of the file.
  - Parsing imported template bodies (`force-deferred`) costs another ~2 ms.
- **The kept copies are thrown away after every compilation,** so a server
  re-checks the same 115 copies every time it compiles the same file. Nothing
  else changes between those compilations.

### Why copies are not kept today

- **Generated names come from one counter per compilation**
  (`gensym prefix` → `prefix__N`, src/gensym.bjo). A check calls `gensym`
  once per renamed binder, per generalised type variable (`'t__N`, `'u__N`),
  and for infer's temporaries.
- **Skipping a check shifts every later name.**
- **Where generated names reach the output:**
  - not in DLL member names (closure classes are numbered separately);
  - in the PDB, as compiler-made locals (`looplive__265__350`);
  - in the DLL, as generic parameter names (`'t__N`).
- **So a compilation that reused a copy would differ from the same file
  compiled alone,** and the determinism test would fail.

## Everything a check does besides returning the copy

From an inventory of `check-copy` and everything it calls (file:line
references are in the appendix). A cache hit must reproduce, or rule out, each
of these:

| # | Effect | Seen later? | Plan on a hit |
|---|---|---|---|
| 1 | The gensym counter advances. Names include the counter, reserved names are skipped (each skip uses a number), and generalised type-variable names inside the copy's types come from it | yes: all later names | **Replay** (below) |
| 2 | New type cells: metavariable, effect and unit counters advance | later metavariable indices shift; no output found to depend on raw indices | Advance the three counters by the recorded amounts, so indices stay identical |
| 3 | The copy's types are `TMeta i` pointing into this compilation's cells | yes | Store the copy **zonked** (every solved metavariable substituted); only ground copies are cached |
| 4 | Pre-existing cells: path compression and level lowering (no visible effect); binding an outer metavariable only when the call's types are open | only for open copies | Open copies are never cached (as today) |
| 5 | `solve-pending` settles **all** of the context's queues (literals, obligations, wanteds, pin equations, ...), including entries that were pending before the check started; blocked entries outlive it | yes: later errors and defaults | Use or fill the cache only when every queue is empty at entry and at exit |
| 6 | `TraitRef` records in the copy have a mutable `resolved` field; the inliner writes it later; `renamed` shares them | yes | Store deep copies; deep-copy them again on every hit |
| 7 | Deprecation warnings (deduplicated per context), `choose-case!` writes (they feed published metadata), `loops-without-exit` entries (lowering's error text) | yes: output | v1: do not cache a copy whose check made any of these; count how many that excludes |
| 8 | First `force-deferred` of an imported body may happen inside the check; its parse calls `gensym` and may reserve names | yes: shifts names | On a hit, force the body at the same point (a no-op once forced) |
| 9 | A failed check leaves queued entries and held cells behind; the caller catches it and warns | yes | Failures are not cached; check as today |
| 10 | Process-wide memo tables (`method-schemes`, `exact-values`, reflection lookups) | no | Nothing to do: pure or idempotent |

## The design

### Replaying generated names

- **During a check that may be cached,** a recording on the compilation logs
  each `gensym` call: its prefix, and the name it returned.
- **On a hit,** the cache calls `gensym` with the logged prefixes in the
  logged order. That advances the counter exactly as the check would have,
  and skips this compilation's reserved names exactly as the check would have.
- **It then renames** every logged name to the name the replay returned,
  over the whole stored copy: binders, references, `TIdent` type arguments,
  types in every node, and `TraitRef` holes and method types. This makes it a
  complete rename (a type mapper over the typed tree), not today's `renamed`,
  which renames only binders and parameters.
- **Result:** the copy a hit returns is the copy a fresh check would have
  returned, name for name, and the counter is where the check would have left
  it. The output stays byte-identical to today's, with no one-time change of
  every generated name.
- **The same replay mechanism** could later cache other per-compilation work
  that calls `gensym`: template parsing (`force-deferred`, ~2 ms), and
  per-declaration results (below).

### What a cache entry holds

- **The copy, zonked:** no `TMeta`, effect or unit cells, and `TraitRef`s
  deep-copied with `resolved` as it was when the check returned.
- **The gensym log:** prefixes and names, in order.
- **Cell counter deltas:** metavariable, effect and unit cells.
- **The dependency log** (next section).
- **The process-wide table:** keyed like today's per-compilation one
  (template key, suspending or not, the ground argument types, keyword
  names). Buckets are matched by template content rather than object
  identity, because template objects may be rebuilt per compilation. Keys
  are hashed without identity hashes on anything but interned `Symbol`s; see
  resolve-once-design.md for why identity hashes are a risk.
- **Bounded:** cleared when it exceeds a size limit, like the start-
  environment cache.

### When a stored copy is valid in another compilation

- **The check reads the compilation's environment:**
  - the bindings of the names the body refers to (qualified to the template's
    origin module);
  - which module-level names of the call site hide a name (`reach-hidden`);
  - which trait methods are in scope (`reach-trait-methods`);
  - which impl each trait call resolves to (the registry);
  - newtype and type definitions.
- **Proposal, a dependency log:** while a cacheable check runs, record every
  environment read that influences it, as a key and the answer. On a hit,
  re-read each key in the current environment and compare.
  - Name → binding: compare the origin module, the original name and the
    scheme.
  - Trait call → impl key.
  - Hidden names → the call site's own bindings.
  - Validation costs one lookup per entry, against ~120 µs for a check.
- **A conservative first version, if the log is too invasive:**
  - cache only templates of imported modules;
  - key additionally by the identity of the cached start environment (the
    imports' checked state, already shared across compilations);
  - reject a hit when the current file defines a module-level name the
    template's body refers to, or an impl of a trait the body calls.

### Verification

1. **Shadow mode:** on every hit, also run `check-copy`, then compare the
   resulting copy (after renaming), the counter, the cell counters and the
   logs with what the hit produced. Fail on any difference. Run it over the
   self-build and all 649 test programs, compiled both alone and in one
   batch, so that hits happen.
2. **Byte identity** against the previous commit: self-build, and the IL of
   all test programs.
3. **The determinism test** (cold against warm and kept workers) is the real
   test of the cache, since warm compiles hit and cold ones miss.
4. **Timing:** warm phases (6 vs 81 compiles in one process, one core, mean
   of three) and a self-build A/B.

### Expected result

| | per warm file |
|---|---|
| `check-copy` today | 13.4 ms |
| Hit: replay ~100 gensyms, rename the copy, deep-copy `TraitRef`s, validate the dependency log | ~1-2 ms (estimate) |
| Copies excluded by effect 7, or by failing validation | unknown; measured first |
| **Gain** | **~8-11 ms, ~7-9%** |

- **Our track record:** recent profile-based estimates delivered ~40% of
  what was predicted. The table is an estimate until the first step is
  measured.
- **Batch builds:** different files with the same imports would share
  copies too. The self-build gain is unknown.

## Later: reusing whole declarations

- **The warm target describes an edit loop:** a server recompiling a file
  after a small change. Between two compiles most declarations, and
  everything derived from them, are unchanged.
- **Caching per top-level declaration** (its checked, inlined and lowered
  forms, keyed by its text and a dependency log as above) would skip most of
  a recompile. Generated names would be replayed the same way.
- **Caveat on measuring it:** the current benchmark recompiles an identical
  file, so declaration reuse would make it trivially fast without saying
  anything about the edit loop. It needs its own benchmark: change one
  declaration, recompile.
- This is out of scope here; it is listed because the copy cache builds two
  of its prerequisites (gensym replay and dependency logs).

## Alternative: typed templates

Publish templates already type-checked (with type variables and trait
constraints), and splice by type substitution and renaming instead of
re-checking.

- **Pros:**
  - works in cold compiles too, not only warm ones;
  - removes template parsing;
  - no dependency log.
- **Cons:**
  - a template is checked at the call's types today, which picks trait
    impls, .NET overloads and numeric literal types at those types. A
    generically typed template needs a resolution pass after substitution,
    so part of the check's cost comes back.
  - the copies' generated names change, so the output changes once and byte
    identity with the previous commit is lost for that commit;
  - the published metadata format changes.
- **Reach:** ~9-10 ms per warm file, cold included.
- **Could come later.** The copy cache does not preclude it: typed templates
  would make misses cheaper, and the cache would make hits cheaper still.

## Questions for the reviewer

1. Is replaying `gensym` calls in order, then renaming, a sound way to make
   a reused result indistinguishable from a recomputed one? What other
   per-compilation counters or orders could a check influence that the
   effect table misses?
2. Are type-cell indices really unobservable in the output (maps keyed by
   metavariable index, iteration order)? Advancing the counters on a hit
   makes this moot, but at the cost of allocating unused cells.
3. Dependency log against the conservative key: which is less likely to
   reuse a copy wrongly, and which reuses more?
4. Effect 5: requiring empty queues at entry and exit. Is that likely to
   hold for most splices, given that `monomorphise` and `publish-bodies` run
   on the same context before inlining?
5. Is there a simpler formulation: for example, making `gensym` numbering
   local to each top-level declaration (a one-time output change), so that
   a copy's names depend only on its declaration's own count and replay
   becomes unnecessary?

## Appendix: where the effects are written

| # | Written at |
|---|---|
| 1 | gensym.bjo:135-141; callers: alpha-rename.bjo:51,54, trait-inline.bjo:1089, infer.bjo:199,918,1272,1289,1983,1989,2641,4065, unify.bjo:1246,1255 |
| 2 | types.bjo:376-391 (`fresh-meta-at!`), 542 (`fresh-effect!`), 578 (`fresh-unit-cell!`) |
| 4 | types.bjo:432 (`compress-meta!`), unify.bjo:767,776, trait-inline.bjo:1255,1260 |
| 5 | check-env.bjo:304-305, 376-380, 411-419, 501-508; obligations.bjo:1094-1148, 848-850, 914-915 |
| 6 | typed-ast.bjo:165-171; obligations.bjo:760,790; trait-inline.bjo:1516; typed-map.bjo:246-249 |
| 7 | check-env.bjo:627-633 (warnings), 467-468 (`choose-case!`), 311-312 (`loops-without-exit`); exports.bjo:1443 |
| 8 | per-compilation.bjo:82; load-dll.bjo:276 |
| 9 | trait-inline.bjo:1940-1945 |
| 10 | obligations.bjo:587-601; unit-table.bjo:767-775 |

## Measured before building (2026-12-15)

Temporary counters around every check of a copy at ground types:

- **Every ground copy qualifies.** On the benchmark (115 checks) and on all
  649 test programs (12,576 checks), no check found work queued at entry or
  left at exit, warned, recorded a case choice or a loop without exit, and
  every template was imported. A check generates ~3.5 names.
- **But the cacheable copies are the cheap ones.** Per warm file of the
  benchmark (6 vs 41 compiles, two runs):

  | copies | checks | ms per warm file | per check |
  |---|---|---|---|
  | kept (ground): cacheable | 85 | 3.6 | ~43 µs |
  | not ground (an open effect cell): not cacheable | 30 | 7.0 | ~235 µs |

- **So the design as written reaches ~3.6 ms,** ~2.5-3 ms after the cost of
  hits, about 2.5% of the file, not 8-11 ms.
- **The expensive copies are the 30 with an open effect cell:** `-?->` loop
  helpers in `Eq` on collections, `count`, `->list`, `fold`. Each is checked
  at ground value types, but whether it suspends is decided later, per
  member (`select-doubles`). Caching them needs the stored copy's effect
  cells abstracted and given fresh cells on every reuse: a complete type
  mapper over the typed tree, cell chains kept as they are. That is the
  item compile-speed-tried.org records as "dropped: unsound as is" for the
  per-compilation cache, here across compilations as well.
