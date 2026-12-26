# Less work per compile

Status: open, 2026-12-16.

- Part 1, selective inlining, was tried and dropped 2026-12-22: it gained
  little compile time and made some programs up to 18 times slower. See
  compile-speed-tried.org.
- Of part 2, the table of a type's methods by name is built (66f33f3). The
  rest has not been followed up here.

Goal: bring a warm compile of `199_mutable_collections` (650 lines) from ~90 ms
toward 65 ms by doing less work, not by speeding up single functions.

## Measurements

All per warm compile (JIT build, one core), from phase totals of 21 runs minus
6 runs, divided by 15. The reliable CPU profile uses `DOTNET_ReadyToRun=0` and
TraceEvent; speedscope traces of R2R builds misattribute leaf frames.

| Phase | ms | Notes |
|---|---|---|
| emit | 21.5 | 4,841 typed nodes, ~4.4 µs each; top leaf method 0.6% |
| to-ir | 17.1 | ~3.5 µs per node |
| check | 13.6 | 2,931 source nodes, ~4.6 µs each |
| inline | 10.1 | `splice-template` 63%, `make-copy` 20% |
| env / imports | 6.7 | the first compile adds ~400 ms once |
| mono | 3.1 | |
| ~25 small passes | ~18 | each 0.3-4 ms |

- Library code is 39% of the typed nodes after inline in this file (2,931 own,
  +436 from mono, +1,474 from inline); 76% in `404_scan`; 12-65% in small tests.
- Library code costs about 31 ms per compile: inline and mono (~13 ms), plus
  about 39% of to-ir, emit and the later passes (~18 ms, assuming cost
  proportional to nodes).
- GC pauses are 6% of the time. Allocation is a measure of work done, not the
  cost itself.

## Part 1: selective inlining

### Why not inline on the IR

- On the IR, seqs are already iterator classes, lambdas closure classes and
  matches type tests, so fusion, lambda specialisation and `simplify` no
  longer apply.
- Generic IR has its casts and boxing chosen at generic types; inlining at
  concrete types would need re-specialisation.
- No IR is published in `.bjoi`; it would need a new codec, and closure classes
  and internal members of other assemblies.
- An IR inliner would also need a new IR simplifier.

### What inlining buys today

Every splice falls back to a call (`trait-inline.bjo:2328`: "The call is always
a correct answer"); lowering and to-ir handle any call. Inlining is an
optimisation only. Its payoffs:

- seq fusion: only fuses seqs written or spliced in place (`seq-fusion.bjo:5-8`);
- `:for` loops: `iterable-*` methods spliced into the loop;
- functions given a lambda (`GivenFunction`): the lambda body is substituted;
- `simplify`: case-of-known-constructor, record splitting, dead locals;
- vector loops: only loops visible in the caller.

For a small plain body, a call costs little: .NET's JIT inlines small methods.

### Plan

1. **Measure the payoff per splice.** Classify each splice by kind (seq producer,
   iterable method, given a lambda, trait method, plain `#:inline`). Count per
   kind:
   - nodes added;
   - whether `simplify`, fusion or vector loops rewrote anything in it.

   Then measure compile time and node count with each kind left as a call.
2. **Choose the policy.** Keep the kinds whose splices enable later passes.
   Leave the rest as calls, marked `AggressiveInlining` if emit can set it.
3. **Re-examine mandatory inline traits.** They are spliced even with
   `optimize #f`, but landing pads exist for them (`lowering.bjo:549-560`).
4. **Measure run time as well.** The output changes (calls instead of bodies),
   so compare the run time of the benchmark programs and the self-build with
   and without the change.

Risks:
- run-time regressions where the JIT does not inline (large bodies, generic
  virtual calls, calls across assemblies);
- loop lowering reads a function's own key to keep self-calls as calls
  (`trait-inline.bjo:2373`);
- doubles: effect cells are grounded after inline.

Ceiling: the ~31 ms of library code, less what the kept splices cost.

## Part 2: resolve once, in to-ir and emit

### History

`resolve-once-design.md` built two of its four parts:
- the `ir-type` memo gave ~1 ms and was dropped;
- emit signature recipes shipped (cc19a11), and the token caches on top were
  removed (0.2 ms).

Per-call-site caches gave no wall gain (`compile-speed-tried.org` row 53).
Expect gains from removed reflection arrays and string keys, and measure each
step with phase timers before going on.

### Per-node work found

- **Global calls in to-ir** (`apply-checked`, `to-ir.bjo:1175`): a chain of
  string searches, interning and map lookups, then `imported-function`, which
  builds class names and calls `GetParameters` per candidate. Nothing is cached
  per callee. `module-function?` repeats the chain for function-typed
  identifiers.
- **`ir-type`** per node and per argument: builds a fresh `IrType` tree; a
  function type builds "System.Func`N" and resolves it by string.
- **.NET members in to-ir**:
  - `resolve-foreign-method` calls `GetMethods` and `GetParameters` and ranks
    candidates by `canonical-type` strings, on every call;
  - `clr-member-of`, `resolve-data-member` and `resolve-builtin` likewise.
- **Emit**:
  - `method-token`, `member-ref` and `method-spec` build string keys with base64
    blobs;
  - `coerce` does string compares and map lookups per argument;
  - `implicit-conversion` scans `GetMethods` without a cache;
  - `branch-plan` and `relaxed` make ~10 int-keyed maps per method body where
    arrays would do.
- **to-ir locals**: `bound-type` uses `list-ref` on the locals list, so a local's
  type costs O(locals).

### Plan, in order

1. Per-process caches of .NET member resolution, keyed by type token and name:
   - `resolve-foreign-method` candidates with their bound parameter shapes;
   - `resolve-static-method`, `clr-member-of`, `resolve-data-member`,
     `definition-method`;
   - in emit, `implicit-conversion` and `decimal-conversion`.
2. Emit cache keys from integers: parent token, string handle and blob handle
   offsets (`GetOrAddBlob` already deduplicates), not base64 text. Precompute
   `own-path` per declared type.
3. A per-compilation table of global callees in to-ir, keyed by symbol and call
   shape, holding the resolved member. This replaces the `module-function` and
   `imported-function` string chain. It does not touch the checker.
4. `bound-type` from a vector of local types.
5. Only then: integer local ids before to-ir (ceiling ~1.6 ms, to-ir `bind`) and
   the checker's environments.

Each step must keep the output identical, so verify it with the usual identity
checks (tests, std, self-build).

Check first: some shared maps are keyed by `ClrType`, whose hash is an
identity hash (`resolve.bjo:1720`, `ir.bjo:~103` and `~125`,
`dotnet-interop.bjo:420`). This matters only if one of them is iterated in a way
that reaches the output.

## Measuring

- Per warm compile: phase totals of 21 runs minus 6 runs, divided by 15.
- Hot spots: `DOTNET_ReadyToRun=0` and the TraceEvent scripts; timers in the code
  to confirm before building anything.
- Wall-clock A/B: R2R bundles (`bundle.sh --r2r`), median of alternating rounds,
  `taskset -c 3`.
