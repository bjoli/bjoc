# Design: Pre-Monomorphization (`:specialise`)

Status: built, 2026-12-20: `:specialise` (de77eda) and the assembly that the
modules of a project share for their copies, `.bjo/__mono.dll` (427d7c0,
bc98094). Partial specialisation (v2) is not built: `:specialise` takes
complete types only.

## Problem & Motivation

Today, several stdlib functions are monomorphic on `Vec` (or split into per-container variants): `string-join` takes `(Vec string)` alongside a separate `string-join-list` (`lib/std/prelude/core.bjo:2986-2991`), and `file-write-lines`, `path-join-all`, `bytestring-join`, `bytestring-concat`, and `text-join` all take `(Vec ...)`.

Making these functions generic over `Iterable` lets callers pass `IArray`, `Vec`, `Array`, `List`, or `Seq` through one name — including pipelines over `IArray`-returning producers — without hand-written per-container copies. However, without pre-monomorphization, every importing module that calls a generic stdlib function at concrete types compiles and emits its own duplicate copy via `monomorphise.bjo`.

## Architectural Role (Long-Term Mechanism)

Together, `:specialise` and a **per-package monomorphized assembly** (`<pkg>.__mono.dll`) form the long-term deduplication architecture (not a stopgap):
- **Evidence (witness) structs** (passing trait dictionaries as struct type parameters for .NET JIT specialization) are ruled out permanently.
- **Libraries (`lib/std` and third-party packages):** use `:specialise` so the library author pre-builds the common instantiations once in the library's own `.dll`.
- **Packages (`<pkg>.__mono.dll`, the project-wide pass from `Todo.org`):** each `bjo` package shares one monomorphized assembly for all unforeseen instantiations across its modules (including combinations involving the package's own types, such as `map-empty__at_Symbol__HMType` or `list-contains?__at_Symbol`).
- **Single-file builds (outside a package):** keep local copies via `instantiate-defun` as today.

### Startup & Binary Size Benefits
- **ReadyToRun (R2R) startup:** stdlib copies live in std's R2R composite image, so user modules (which are not R2R-compiled) call pre-compiled native code instead of JITting a duplicate copy on startup.
- **Native AOT binary size:** under Native AOT, each module's duplicate copy is compiled separately into native code; sharing one copy in std shrinks AOT binaries.

---

## Measured Baseline (Before Implementing)

Measured across all compiled assemblies in the repo (`src/*.dll` and `lib/**/*.dll`) by scanning method definitions containing `__at_`:

| Scope | DLLs | Total methods (IL) | All `__at_` copies (IL) | Unique `__at_` names | Redundant duplicates (IL) |
|-------|------|--------------------|-------------------------|----------------------|---------------------------|
| `src/` (bjoc self-build) | 163 | 17,269 (2.75 MB) | 551 / 3.2% (29.0 KB / 1.1%) | 276 (51 in >1 DLL) | **275 / 49.9% of copies** (13.0 KB / 0.5% of total IL) |
| `lib/` (stdlib) | 99 | 20,817 (1.57 MB) | 156 / 0.7% (10.0 KB / 0.6%) | 115 (20 in >1 DLL) | **41 / 26.3% of copies** (1.4 KB / 0.1% of total IL) |

Top duplicated imported copies in `src/` today:
- `list-contains?__at_string`: **46×** (1,932 B)
- `list-contains?__at_Symbol`: **31×** (1,209 B)
- `list-sort__at_string`: **22×** (1,628 B)
- `array-sort!__at_string`: **22×** (3,124 B)
- `file-exists?__at_string`: **17×** (663 B)
- `hashset-empty__at_Symbol`: **16×** (256 B)
- `map-empty__at_Symbol__Symbol`: **15×** (240 B)
- `list-contains?__at_int`: **15×** (555 B)

In `fsc-comparison.md`, `mono` accounts for ~15 ms / file (~5.5% of warm compile time).

**Takeaway:** redundant IL size is currently modest (0.5% of `src/` IL), so making std functions like `string-join` or `file-write-lines` generic over `Iterable` is acceptable even before `:specialise` lands. `:specialise` pays off primarily for R2R startup, Native AOT size, compile time as more std APIs become generic, and eliminating the 15–46× duplicates already present in `src/`.

---

## Surface Syntax

A top-level directive in the defining module using named type-variable bindings:

```scheme
(:specialise string-join
  ((%c (IArray string)))
  ((%c (Vec string)))
  ((%c (Array string)))
  ((%c (List string))))
```

- First argument: an exported constrained generic `defun` defined in the current module.
- Remaining forms: each is a list of `(%var Type)` bindings naming the function's type variables explicitly (no positional guessing; extends cleanly to v2 partial specialisation).
- Multiple `(:specialise ...)` directives for the same function accumulate.
- Validation (compile-time **errors**, not warnings):
  - Reject if the target is not a constrained generic `defun` defined in the current module.
  - Reject if the target is marked `#:inline` (inline functions are spliced at call sites, so there is no copy to call).
  - Reject if a binding names an unknown type variable, binds the same variable twice, leaves any type variable unbound (in v1), or binds a type containing a free type variable (`type-key` returns `None`).
  - Reject if any required trait constraint cannot be resolved in the defining module, or if checking the requested copy fails.

---

## Compiler Pipeline Changes

### 1. Parsing & AST (`src/decl-parser.bjo`, `src/ast.bjo`)
- Add a top-level declaration form `(DSpecialise name type-arg-lists range)`.
- Resolve each type argument list via `resolve-type-annotation` during checking to `(List HMType)`.

### 2. Defining Module — Generating & Exporting Copies (`src/monomorphise.bjo`, `src/compiler-main.bjo`)
- Seed `monomorphise`'s worklist with the requested `(name, concrete-types)` pairs from `:specialise` **before** scanning call sites.
- Reuse existing machinery:
  - `type-key` + `copy-name` (`f__at_<mangled-types>`) for deterministic naming.
  - `check-addendum` to check each copy in the defining module's environment so trait constraints are discharged and `trait-inline` can inline `Iterable` loops.
- Mark pre-specialised copies as **exported** (`public static` in the emitted `.dll`), unlike call-site copies which remain internal.
- Pre-specialised copies are explicitly requested by the module author: do not silently drop them under the per-module node budget; report a compile error if a requested copy fails to check.

### 3. Metadata (`.bjoi`) Format (`src/metadata-write.bjo`, `src/metadata.bjo`, `src/import-view.bjo`)
- Add a `specialisations` section to module metadata (bumping the `.bjoi` format version):
  - Each entry: `(Tuple original-name type-keys specialised-name)`, sorted deterministically by `(original-name, joined-type-keys)`.
  - Record each specialised copy's checked `DefInfo` (including its real signature, effects, and raises) in `defs`.
- Note on effects/raises: callers are type-checked against the generic signature *before* `monomorphise` runs, so a pre-specialised copy's tighter effects or raises are **not** visible to callers' type/effect checking (exposing them would require checking to know about specialisations, a separate and larger change). Recording the copy's real effects in `.bjoi` is still good practice for metadata accuracy.
- When `import-view` loads an imported module, build a lookup table `(Tuple module-key original-name type-keys) -> specialised-name`.

### 4. Importing Module — Reusing Pre-Specialised Copies (`src/monomorphise.bjo`)
- When `monomorphise` encounters a call to an imported, non-`#:inline` constrained generic function `f` at concrete type arguments `args`:
  1. Compute `keys = (traverse type-key args)`.
  2. Look up `(module-of f, f, keys)` in the imported `specialisations` table.
  3. **Hit:** rewrite the call directly to the imported `specialised-name` (dropping trait dictionary arguments) — no template instantiation, no local copy.
  4. **Miss:** fall through to `instantiate-defun` as today.
- Skip lookup for `#:inline` functions (they are spliced at call sites, so there is no copy to call).

### 5. Incremental Rebuilds & Staleness
- Because pre-specialised copies are `public static` methods in the defining module's `.dll` called directly by importers, **removing** a `:specialise` entry changes the module's public ABI.
- Early-cutoff / staleness fingerprinting must include the `specialisations` table so removing a `:specialise` entry invalidates and rebuilds dependent callers (causing them to fall back to `instantiate-defun` rather than calling a missing method at runtime).

---

## Per-Package Monomorphization Assembly (`<pkg>.__mono.dll`)

`:specialise` handles combinations the library author can anticipate (`string`, `int`, `IArray string`, etc.), but cannot anticipate combinations involving a downstream package's own types (e.g. `list-contains?__at_Symbol` 31× or `map-empty__at_Symbol__HMType` 6× in `bjoc`). A shared per-package mono assembly handles those automatically.

### Two-Tier Lookup
When a module in package `P` calls an imported, non-`#:inline` constrained generic function `f` at concrete type arguments `args`:
1. **Imported `:specialise` / mono table:** if `f`'s defining package already exports `f__at_<keys>`, emit a direct call to it.
2. **Current package's `<P>.__mono.dll`:** if building inside a `bjo` package and `f` is eligible (not private to a single module, template is published), emit a direct `MemberRef` call to `<P>.__mono.dll::f__at_<keys>` and record `(origin-module, f, args)` in the module's build output (`.bjobuild` or sidecar `.bjomono` list).
3. **Fallback (single-file build or ineligible target):** instantiate locally via `instantiate-defun` as today.

### Parallel Graph Builds (No Bottleneck)
- Because `copy-name` (`f__at_<keys>`) and the monomorphic .NET signature are **100% deterministic**, parallel module workers do **not** need `<P>.__mono.dll` to exist before emitting IL — they emit the `MemberRef` token directly from the computed name and signature.
- After all modules in package `P` finish compiling, one final graph step takes the deduplicated, deterministically sorted union of all requested instantiations across `P`'s modules and compiles `<P>.__mono.dll` **once**.
- `BjolangEntryPoint` / `.deps.json` includes `<P>.__mono.dll` alongside the package's module `.dll`s.

### Incremental Builds & Edge Cases
- **Fast no-op:** if an edit does not change the package's deduplicated set of requested instantiations, `<P>.__mono.dll` is already up to date (0 ms).
- **Additive edit:** if a module adds a new instantiation, only `<P>.__mono.dll` rebuilds — no other modules in `P` need to be recompiled.
- **Visibility / private types:** if any type argument in `args` is a module-private (unexported) type, keep that copy local to the calling module instead of routing it to `<P>.__mono.dll`.
- **Failed instantiations:** only route to `<P>.__mono.dll` when the template is known-instantiable (or validate eligibility before emitting the `MemberRef`), so `<P>.__mono.dll` never fails to satisfy a `MemberRef` emitted by a module.
- **Determinism:** sort the union of requested instantiations by `(origin-module, f, joined-type-keys)` before generating `<P>.__mono.dll` so `check-determinism.py` stays byte-for-byte identical regardless of worker scheduling order.

---

## Coherence & `Seq` Expectations

- **Coherence:** `bjoc` enforces an orphan rule (`refuse-orphan` in `src/trait-decl.bjo`), with std modules exempt (`std-module-key?`), and blanket implementations are only permitted in the trait's own module. A copy made in std is therefore consistent everywhere: no module outside std can implement `Iterable` (or `Eq`/`Ord`/`AsPath`) for `Vec`, `Array`, `IArray`, `List`, `string`, `int`, etc.
- **`Seq` copies:** expect little runtime win from pre-specialising on `Seq` (`IEnumerable<T>`): a `Seq` still iterates through an `IEnumerator`, so a `Seq` copy only removes the `Iterable` dictionary dispatch.

---

## Future Extension (v2): Partial Specialisation

v1 requires all type arguments in `:specialise` to be concrete (`type-key` succeeds).

For functions like `fold` or `vec-map` over `(IArray %a)` where the container carries the `Iterable` constraint but the element type `%a` is unconstrained:
- **Specialise only the constrained type variables** (discharging the `Iterable` dictionary in the copy), and **keep unconstrained type variables as ordinary .NET generic type parameters** (`fold__at_IArray<T, Acc>(...)`) — with **no** evidence/witness structs.
- As noted in `Todo.org`, the main obstacle is that `monomorphise` currently requires every type argument to be concrete, and preserving unconstrained type variables requires agreement with `generalize` on parameter ordering.
- Solving this once enables partial copies for both `:specialise` and normal call-site monomorphization.

---

## Initial Candidates in `lib/std`

1. **Already-generic std functions duplicated 15–46× in `src/`:**
   - `list-contains?` (`string`, `Symbol`, `int`)
   - `list-sort`, `array-sort!` (`string`, `int`)
   - `file-exists?`, `directory-exists?`, `path-absolute` (`string`, `Path`)
2. **Std consumers to make generic over `Iterable`:**
   - `string-join` (`IArray string`, `Vec string`, `Array string`, `List string`)
   - `file-write-lines` (`IArray string`, `Vec string`, `Array string`, `List string`)
   - `bytestring-concat`, `bytestring-join` (`IArray ByteString`, `Vec ByteString`, `Array ByteString`, `List ByteString`)
   - `path-join-all` (`IArray Path`, `Vec Path`, `Array Path`, `List Path`)
   - `text-join` (`IArray Text`, `Vec Text`, `Array Text`, `List Text`)

---

## Package-Wide Copies (Instances Module)

`:specialise` covers what a library knows in advance. A package (as made by `bjo init`) can also make each copy once for all its modules, at whatever types they call.

### Problem

Monomorphise runs inside each module's compile. It sees only that module's calls and puts the copies in that module. Measured on 2026-12-20 over a bjoc self-build (144 modules):

- 345 copies, 126 distinct. The other 219 repeat a copy made in another module.
- 266 of the 345 copies name only std or primitive types (68 distinct).
- `map-empty`: 118 copies, 67 distinct (key, value) pairs. `list-contains?`: 95. `list-sort` and `array-sort!`: 32 each, 8 distinct, with 160 closure classes between them.

The copies still pay off where comparisons dominate. `list-sort` over 50,000 elements, warm, through a copy and through the `Ord` dictionary:

| Elements | Instructions, copy | Instructions, dictionary |
|---|---|---|
| `int` | 23.1 M | 23.9 M (+3%) |
| `string` | 98.9 M | 99.0 M (0%) |
| `(Tuple int string)` | 104 M | 119 M (+15%) |

Wall time differed by 0–4% for `int` and `string` and 4–10% for tuples. A sort of a list is bound by allocation; code that is mostly comparisons shows more of the dictionary's cost.

### Why the Build Order Is Not a Limit

A copy's home must be callable from every caller. With one DLL per module, built in dependency order, a module that declares a type is compiled before the modules that ask for copies at it. This holds only while every DLL is complete when the modules above it are compiled. Neither .NET nor bjoc needs that:

- A call into another assembly is stored by name: assembly, type, method and signature. The runtime resolves it when the call first runs. bjoc writes its own IL, so it can emit a call to a copy that does not exist yet. `copy-name` is deterministic, and the caller knows the copy's signature.
- The runtime allows assemblies that reference each other, because it resolves each reference lazily. C# compilers make such cycles hard to build; bjoc does not use one.

### Design

1. Each module compiles as today, except that a call that needs a copy is emitted as a call to the copy's name in the package's instances module. The module records the demand: the callee, the type arguments and the copy name.
2. After all modules of the package are compiled, the build makes the instances module from the union of the demands. Each copy is made once and checked as `check-addendum` checks a copy today. The instances module references every module of the package, so it can name all their types. A copy whose body needs another copy adds that copy to the same module.
3. Type checking does not change. Copies are not part of any module's interface, so no module is checked again and there is no fixpoint across modules.
4. A new demand changes only the calling module and the instances module.

This covers every instantiation, including copies at types from two modules that do not import each other, such as `(Tuple A.x C.y)`, and copies of the package's own functions.

### Open Problems

1. **Access.** A copy of a package function may call helpers its module does not export, or use private types. From another assembly those are inaccessible unless the module grants access. Implicit exports solve the naming problem for templates; .NET's access rules are a separate problem.
2. **Build records.** If a module's build record treats every change to an assembly it calls as stale, each change to the instances module rebuilds the package. The record must depend on the copies the module calls, not on the whole assembly. Check what the records hash today.
3. **Tooling.** `bundle.sh`, the ReadyToRun composite image, `deps.json` generation and Native AOT must accept the reference cycle. The runtime does; the tools are untested.
4. **Completeness.** A call to a copy that was never made raises `MissingMethodException` when it first runs. Every build, including a partial one, must build the instances module.
5. **Dynamic loading.** Plugins and REPL entries are loaded at run time. Each needs its own instances module, or keeps today's per-module copies.

### Relation to the Rest of This Design

- `:specialise` stays for libraries. A dependency's copies at the dependency's types are made in the dependency, and the package's instances module uses them on a hit.
- v2 (no copy per unconstrained type variable) reduces the number of copies before deduplication: `map-empty`'s 67 pairs become one copy per key type.
- A function that only stores its dictionary, such as `map-empty` storing its comparer, gains nothing from a copy and could pass the dictionary instead.

### First Step

Test the cycle in isolation: two small assemblies that call each other, built by bjoc's emitter, then run through `bundle.sh` and the ReadyToRun step. If the tools accept it, the remaining work is in the build driver and the build records.

## Verification Plan

1. **Unit tests (`TestFiles/`):**
   - Defining module with `(:specialise ...)` imported by a caller: verify the caller emits a direct `call` to `Lib_Module::f__at_...` with no local copy generated.
   - Calling the same function with a non-pre-specialised user-defined `Iterable` type: verify fallback to `instantiate-defun` still works.
   - **Rebuild / staleness test:** build a caller against a library with `(:specialise ...)`, remove the `:specialise` entry from the library, rebuild, and verify the caller is rebuilt and still runs (no `MissingMethodException`).
   - **Per-package mono test:** multi-module package calling the same imported generic function at a package-local type (e.g. `list-contains?` on a package record): verify the copy exists once in `<pkg>.__mono.dll` and zero times in the individual module `.dll`s, and verify incremental rebuilds when adding/removing an instantiation.
   - Error tests: non-generic or non-local target, `#:inline` target, wrong type-arg arity, free type variable, unresolved trait constraint.
2. **Determinism & full suite:**
   - `python3 check-determinism.py src/main.exe .`
   - `bjo/bjo task test`
3. **Compile-speed & size check:**
   - Re-run the `src/*.dll` `__at_` copy scan and measure warm compile time + R2R/AOT size before and after adding `:specialise` to the top std candidates.
