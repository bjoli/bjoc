# Typed inline templates

Status: built, 2026-12-16 (3310544, 6af556e). Imported templates are published
as typed bodies only, without their text. This is the working note from the
time.

## Goal

Replace `check-copy` (trait-inline.bjo) with instantiation of a typed body
that the defining module publishes.

Per warm file of `199_mutable_collections`, `check-copy` costs 13.4 ms of
the ~27.9 ms inline phase (`infer` 8.0, `freshen` 2.3, settling 1.5,
`add-local-binding` 0.8). Its 115 checks come from 85 distinct templates,
so checking each template once per compilation and reusing it gains little.
The body must be checked once, where it is defined.

## What we know

- Each template is an ordinary `defun` of its module (`publish-bodies`
  picks `#:inline` defuns and defuns that take a function). The defining
  module therefore already holds a generically checked `TDefun` for it.
- A template with a `(where ...)` is refused unless its constraints are
  CLR-only (`only-clr-constraints?`), so a body has no dictionary-passing
  trait calls. CLR member calls under such constraints are resolved only
  at the call's types.
- `generalize-with` binds the generalized cells to `TVar 't__N`, so a
  body's types read through the cells name the scheme's variables. Cells
  local to the body that do not occur in the function's type stay
  unsolved, shared by every use of the body.
- The copy cache (inline-copy-cache-design.md) reaches only ~3 ms: the
  expensive copies (30 per file, 7.0 ms) are effect-open, and a copy cache
  keyed on ground types cannot reuse them. Instantiation handles them
  naturally, with fresh effect cells.
- A v1 experiment (late unification: check the copy with fresh parameter
  types, unify with the call's afterwards) failed for 5 of 20 copies, all
  with fully unknown receivers (`.CompareTo`, `hi` field). That design
  was too weak. It does not show a generic check is impossible: the
  definitions themselves check.

## Plan

1. **Codec for typed bodies (done, 2026-12-15).** `put-texpr` and
   `get-texpr` in typed-interface.bjo cover every `TExprNode`,
   `TPatternNode`, `TraitRef` (with `resolved`), `LocalFun`, `TLoopMember`
   and the .NET metadata. `BJOC_CHECK_BODY_ROUNDTRIP=1` writes every
   checked body with its cells, reads it back and compares the bytes and
   the typed dumps. It passes over all 649 test files and the whole
   self-build. Not yet part of the published format.
2. **Shadow v2, own-module templates (done, see results below).** For each splice of a template the
   compiled module defines itself, instantiate its `TDefun` body:
   - match the definition's parameter types against the call's argument
     types (type variables and effect cells);
   - give the body's own unsolved cells fresh cells;
   - freshen local names, apply the qualification;
   - resolve trait refs and CLR members at the new types.
   Compare its typed dump with `check-copy`'s (made names normalized).
   Count matches and classify differences. No format change.
3. **Publish typed bodies (done, 5a66d8c).** `TypedTemplate` entries in
   the typed section, `typed-section-version` 2. The scheme's variables
   stay `TVar`; unsolved cells are numbered placeholders. Each entry is
   decoded lazily, has a type table, and writes ranges against the one
   before. Doubles get no entry yet, and a `by-colour` body is published
   at the ordinary colour with a flag. std's `.bjoi` files grow 4.50 to
   5.87 MB; cold and warm compile times are unchanged.
   - Next, decided 2026-12-16: a shadow over imported templates (needs a
     std rebuilt by this compiler), gated on its match rate and a gain
     of at least ~5 ms per warm file; then the switch, with `check-copy`
     as the fallback; doubles at a polymorphic colour only if they
     matter.
4. **Instantiate imported templates**, with `check-copy` as the fallback
   for any body the instantiation cannot handle, and a shadow mode that
   compares both.
5. Remove the untyped publication once every template instantiates.

## Shadow v2 results (2026-12-15)

Patch: typed-templates-shadow.patch, compared with typed-templates-shdiff.py (both untracked, not committed; apply on ff18c5d). Under
`BJOC_SHADOW_TYPED`, each copy of an own-module template is also made by
instantiating the module's checked `TDefun` (or `TImpl` method). The typed
dumps of both are compared, with made names normalized (`shdiff.py`).

Instantiation, as tested:
1. Each type variable of the definition's function type and each `EPoly`
   (one shared cell) gets a fresh cell, and each cell local to the body a
   fresh cell of its own.
2. The instantiated function type is unified with the callee's type at the
   call (`TApply` callee, or a `TTraitCall`'s `method-type`).
3. Every type of the body is substituted (through the codec, for the
   experiment). Node types and `TIdent` type arguments are pruned, which
   reduces associated-type projections. A trait ref's `method-type` is not
   pruned: the copy keeps the projection there.
4. A recursive call gets the instantiation's type arguments: in the
   definition it is monomorphic.
5. Local names are freshened (`freshen-typed`), the qualification applied,
   and unresolved trait refs resolved (`resolution-of`).

| Corpus | Attempted | Same | Differ | Fail |
|---|---|---|---|---|
| 649 test files | 663 | 656 | 2 | 5 |
| std (scratch build of all 99 modules) | 1589 | 1587 | 2 | 0 |
| self-build | 238 | 237 | 1 | 0 |

Not attempted: in the tests, 13 templates without a plain definition. In
std, 182 doubles and colour twins (std/stream's async iterables,
`defbjouble`s).

Every difference falls in a known class:
- **Doubles** (`vec-for-each`): the template is the `#:bjo` body checked
  at the call's colour. The module's `TDefun` of that name holds the
  `#:sync` body. The `__bjo` twin was checked at the suspending colour and
  does not unify with a sync call (28 of 28 fail). The defining module
  must check the bjo body once at a polymorphic colour to publish it.
- **Effect defaulting** (`driver::sub-batch`): the copy's settling makes
  an unconstrained effect cell sync, while instantiation leaves it open.
  Instantiation must default the same way.
- **Trait refs with a non-ground hole** (test 445, blanket impl at
  `(List ?1)`): `check-copy`'s solver resolves it; `resolution-of`
  requires a ground hole. Use the solver's resolution.
- **Member-level `(where ...)`** (test 197, 4 fails): `fill!` is declared
  `(-> %c %s void) (where (Iterable %s #:elem %added #:cursor %k))`. The
  definition's parameter types hold projections that only the
  constraint's pins reduce, so instantiation must instantiate the member
  constraints (with their pins) along with the type.
- **`Procedure` impls** (test 453, 1 fail): the impl's target is
  `Procedure`, which stands for any function type. The definition's
  parameter type is that head, and the call passes a function type, so
  matching needs the checker's special case.
- **Macro-written names** (test 483): instantiation qualifies a name a
  macro wrote that the copy leaves bare. Probably harmless; to check.

Cost, 653 warm copies of the tests, one core:
- `check-copy`: 26.9–30.6 ms.
- Instantiation: unify 1.6, encode 14.0, decode 5.5, prune 1.4,
  freshen 4.9–7.2 ms.
- The real path never encodes at a call: the body is decoded from the
  interface. Without the encode: ~14–16 ms, about half of `check-copy`.
  Freshening while decoding (one pass) brings it to about a third.
- These are small own-module templates. Instantiation does not depend on
  the effects, so the effect-open copies of the benchmark (235 µs each in
  `check-copy`) should gain the most. Estimate for `199_mutable_collections`:
  `check-copy`'s 13.4 ms per warm file becomes ~4–5 ms (~9% of the
  file's ~97 ms).

## Shadow over imported templates (2026-12-16)

Patch: typed-templates-shadow-imported.patch (untracked; applies on
5a66d8c). Each copy of an imported template is also made from the
published `TypedTemplate` (`lookup-template` in typed-imports, keyed as the
inliner keys templates). Placeholders are never read through the live
cells: each `TVar`, `TMeta`, `EMeta`, `UMeta` and `EPoly` gets a fresh cell.
Node types, `TIdent` type arguments, and trait-ref holes and resolved type
arguments are pruned after unification.

Two faults of 5a66d8c, found by the shadow and fixed in exports.bjo:
- The templates were taken from `typed`, which in `library-metadata` holds
  the bodies after inlining and lowering (dictionary calls,
  `TInterfaceCall`). They now come from `checked`.
- Doubles were published (`vec-filter`, `mutablemap-for-each`): the
  `double-defs` test missed them. A function whose `__bjo` twin is an own
  definition is now skipped.

Results with std and the test fixtures rebuilt (ranges and open effect
cells normalized, see below):

| Corpus | Copies | Same | Differ | Fail | No entry |
|---|---|---|---|---|---|
| 649 test files | 11785 imported | 11599 | 154 | 32 | 479 (doubles) |
| `199_mutable_collections`, per file | 111 | 106 | 3 | 2 | 2 (doubles) |

Normalized before comparing:
- **Ranges.** A text copy numbers lines from 1 within the body text; the
  typed body keeps the definition's real lines. The typed ranges are the
  right ones; sequence points of inlined code change.
- **Open effect cells.** The definition's settling made local loop lambdas
  sync; the copy leaves their cells open until later settling.

Remaining classes:
- `def*` is `TDefMatch` in the definition and `TLet` in the copy (66,
  `read-digits`). Same meaning.
- Projections left in trait-ref `method-type`s and in pattern types (~60).
  Patterns are not pruned yet.
- Casts resolved at the definition (`BjoInterop.As`, 3 per benchmark file).
- Units: an unsolved unit cell stays where the copy has none (`Refable`).
- One effect: `on-signal`'s lambda is `-bjo->` where the copy has `->`.
- Fails: member-level `where` (`add-all!`, `fill!`), `Procedure`, numerics
  with units (`sqr`, `positive?`).

Cost per warm `199_mutable_collections` file (41 copies, one core):
`check-copy` of imported templates 12.0 ms; instantiation 5.2 ms (unify
0.6, decode 1.5, prune 0.9, freshen 1.3, trait resolution 0.3, forcing
entries 0.5). The experiment's encode (3.3 ms) is not part of the real path.
Gain ~6.8 ms per file, above the 5 ms gate; a decoder that substitutes and
freshens in one pass should bring it to ~8–9 ms.

## The switch (2026-12-16)

`typed-copy` in trait-inline.bjo makes each copy of an imported template
from its published `TypedTemplate`, and `check-copy` makes it when that
returns None or raises. `BJOC_TYPED_TEMPLATES=0` turns it off.

Instantiation (`instantiate-copy`), with one decode and no encode:
1. Each `TVar`, `TMeta`, `EMeta`, `UMeta` and `EPoly` of the entry's type
   table gets a fresh cell.
2. The instantiated definition type, units erased, is unified with the
   callee's type at the call.
3. The table is pruned once; the body is decoded against it, with the
   ranges' file set to the dll path (as a text copy's ranges are, so
   neither makes sequence points).
4. Settling: a recursive call takes the copy's type arguments; each trait
   call is resolved (`resolution-at` with type variables admitted, as the
   checker resolves `(= x y)` at `(Tuple %a %p)` by its head); a `def*`
   clause that binds a plain name becomes `TLet`, as the text writes it.
5. Locals are freshened, open case names resolved, the qualification
   applied.

Falls back to `check-copy` for: no entry (doubles), a suspending copy, a
`by-colour` body, a suspending argument, member-level constraints, a
definition type with `TAssoc` or `Procedure`, and a definition arrow that
is sync where the call has an open effect cell (unify would fix the
caller's callback sync; cells have no rollback).

Verified, switch off against on, made names renumbered, sequence points
kept:
- std (99 modules, built from source): 99 identical.
- self-build (139 dlls): 139 identical.
- 649 test files: 648 identical. In test 368, a match-failure message in
  an inlined `grade` now gives the match's real position in
  comparison_lib (`15:6`) where the text copy gave `1:4`.

Two faults found by the comparison and fixed before it passed: trait calls
at the caller's type variables stayed unresolved (dictionary calls in
priority-queue's and orderedmap's `=`), and `def*` clauses kept their
`TDefMatch` (an extra local per binding in test 404).

Warm `199_mutable_collections`, 41 vs 6 files, one core, R2R bundle of
src, 4 rounds: off 106.3 ms per file (104.0–107.7), on 100.6 ms
(99.8–101.3), ~5.7 ms less. 98 typed copies per file, none failed.

## Fallbacks after the switch (2026-12-16)

Trace: scratchpad copy-fallbacks-trace.patch (`BJOC_COPY_FALLBACKS=file`
writes the reason, key and `check-copy` time of each fallback).

| Reason | 199 warm, per file | 649 tests | Self-build |
|---|---|---|---|
| no entry (doubles) | 2 copies, 0.32 ms | 467, 81 ms | 181, 30 ms |
| member-level constraints | 2, 0.30 ms | 21, 1.7 ms | 0 |
| other (suspending argument, `Procedure`/`TAssoc`, open effect) | 0 | 575, 33 ms | 64, 5.5 ms |
| suspending copy | 0 | 5, 0.3 ms | 2, 0.1 ms |
| not imported (own module, or monomorphised copies) | 0 | 670, 39 ms | 1771, 153 ms |

Doubles: `list-map`, `list-foldl`, `option-map`, `vec-filter`,
`list-filter`, `mutablemap-for-each`. They cost 0.3% of a warm benchmark
file and 0.08% of the self-build (36.5 s): not worth doing for speed.

Before the text bodies can go, every imported fallback needs a typed path:
doubles, member-level constraints, the "other" class and suspending
copies. The monomorphiser also copies imported functions from their
published text bodies (monomorphise.bjo); its `#:inline` copies are the
"not imported" templates with std keys in the self-build.

## Doubles (157951f, 2026-12-16)

A function with a `-?->` parameter now publishes its original `TDefun`:
the template's own source, checked with the signature's `EPoly`. The
exporter publishes a typed template only when the checked body starts
where the template's body does (`same-source?`), which leaves out the
`defbjouble`s: their template is the `#:bjo` body, their `TDefun` the
`#:sync` one. `fixes-open-callback?` counts `EPoly` as sync (no copy in the
tests takes that path).

No-entry fallbacks over the tests: 467 copies (81 ms) -> 41 (6.9 ms). Left:
`vec-filter`, `vec-for-each`, `vec-iter`, `vec-reduce`, `sum-with`. These
need their `#:bjo` body checked once at the ordinary colour in the
defining module. Output identical (std 99/99, self-build 139/139, tests
648/649).

## Dropping the text bodies: progress (2026-12-16)

1. Doubles: done. 157951f (`-?->` originals), f0b39f2 (`defbjouble`s:
   the `#:bjo` body is checked once more at the ordinary colour,
   `note-ordinary-body!`, kept in the `Ctx`'s `ordinary-bodies`, never
   emitted). No copy lacks an entry.
2. "Other" class: 3090754 instantiates definition types with projections
   (566 of 575 copies); trait calls in a typed copy resolve by the hole's
   head, as the checker does. Unifying impl pins and the call's type
   arguments made no difference and was left out.

3. Member-level `where`: 146e441. The checker gives such a method a
   `_dict_<Trait>_<var>` parameter; the copy drops it and unifies each
   associated argument of its type with the projection at the target.
4. Suspending copies: ef23af8. A suspending copy of a definition checked
   at the ordinary colour still falls back (`suspends?`); one of a
   `defbjo` instantiates.
5. Suspending arguments: 0541d0f. `suspending-argument?` compares the
   definition's arrow with the call's position by position. Only a
   callback that may suspend where the definition took it sync or open
   falls back; an async arrow or a type variable does not.
6. Open callback effects: 6bccdd7. A `-?->` parameter is bound sync
   in the body (`body-param-type`), so the published body fixed its inner
   calls sync, while the caller's cell is still open at inline time:
   cells are grounded only in `select-doubles`, after inlining.
   Dropping the guard changed test 074 (`list-map` for `list-map__bjo`).
   Fix: each definition with a `-?->` parameter is checked once more with
   `open-callbacks` set, each such parameter at an effect cell of its own
   (`note-open-callback-body!`, kept in `open-callback-bodies`, never
   emitted, so `select-doubles` never grounds it), and that body is
   published. A function is keyed by its body's start; an implementation's
   method by its template key, as a trait's default body is shared by
   every implementation (keying it by start gave every one the last
   implementation's body). An implementation's method is checked again
   under the trait's signature before `ordinary-half`. `fixes-open-effect?`
   stays for a body whose second check failed and for callbacks declared
   `->`.

Fallbacks left over the 649 test files (trace: scratchpad
copy-fallbacks-trace3.patch): none of an imported template. The
self-build has none either. Left: 670 own-module and monomorphised copies
(240 in the self-build), which `check-copy` makes from text.

Own-module copies read the module's own text, not the published one.

7. The monomorphiser: f6c66d6 and 0b8f1b1. A copy of an imported
   constrained function is its typed template instantiated at the copy's
   types (`instantiate-defun`, sharing `instantiate-template` with
   `instantiate-copy`), the recursive call pointed at the copy. Each
   scheme variable is unified with the demand's type: a variable only a
   `where` clause names (test 413's cursor) is not reached through the
   signature, and left open it became `object` and boxed. A copy of an
   `#:inline` function records the original in its template's `copy-of`,
   and `typed-copy` splices it from the original's entry.
   `BJOC_TYPED_MONO=0` turns it off. Over the tests 2604 of 2610 imported
   copies are typed (none fails); off vs on differs only in PDB local
   names of 217 and 218. Mono phase of the warm benchmark: about -2 ms.

8. The text publication removed: 6af556e (metadata version 41). A
   template or constrained body is published without its body and default
   text, and read without it (39 and 40 are still read, their text
   skipped). Another module's body is copied from its typed entry only; a
   copy that cannot be made falls back to the call with a warning (none
   over std, the tests or the self-build). `BJOC_TYPED_TEMPLATES` and
   `BJOC_TYPED_MONO` are gone.
   - The text also carried the bodies' names into the symbol list, which
     importers reserve and `source-written?` reads. Without them a spliced
     local was shown with its made suffix and got a slot of its own
     (139 tests differed). The names now come from the typed templates
     (`code-names`), and output is identical again: tests 649/649,
     std 99/99.
   - std `.bjoi` total 6.43 -> 4.95 MB; warm 199 file 101.2 -> 96.8 ms.

## Open questions

- **`by-colour` bodies.** `resolve-in suspending` picks a body per
  colour. A typed template needs a checked body per colour.
- **.NET overloads.** A call resolved at the generic types may resolve to
  another overload at the call's types. Under a CLR constraint, the
  definition leaves the call unresolved; instantiation must resolve it.
- **Numeric literals and units.** A literal typed by context at the
  definition (`TInt` at `'a`) takes the call's type by substitution.
  Check that lowering reads only the node's type.
- **Effects.** Effect variables of the definition are matched against the
  call's effects. Check that nothing in a typed body depends on an effect
  beyond node types (awaits are inserted from types later).
- **Names.** Local names are freshened per copy as now. Generated type
  variable names reach the DLL as generic parameter names, so the output
  changes once.
- **Ranges.** `put-range` drops the byte offsets and turns an unset range
  (null file) into `""`. Typed bodies need neither: only the expander reads
  `IsUnset`, and only the syntax reader reads offsets.
- **Diagnostics.** `check-copy` reports errors at the call when a copy
  does not check. A generic body that checks does not fail at a call,
  except for CLR members unresolved at the call's types.
- **Format.** Raising the section version makes old interfaces unreadable
  by the new reader and the reverse; this needs the two-install migration
  of typed-bjoi-design.org.
