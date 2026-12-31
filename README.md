# Bjolang

Bjolang is a Scheme and ocaml-inspired, eager language for .NET with Hindley–Milner type inference, traits and ConcurrentML. This page contains only information about the compiler and how to hack on it. For more info about bjolang the language, look at:  [bjolang.koketteriet.se](https://bjolang.koketteriet.se).

This repository contains the compiler (bjoc, written in Bjolang), the runtime, the standard library, the `bjo` CLI tool, and the tests.

## Installing

Bjolang needs .NET 11. Running programs only needs the runtime, while building from source, `bjo publish`, and Native AOT need the SDK. Earlier versions of .NET will not work, since the runtime library is built for .NET 11.

### From a release

Prebuilt tarballs are available on [the releases page](https://github.com/bjoli/bjoc/releases) (latest: [v0.5.1](https://github.com/bjoli/bjoc/releases/tag/v0.5.1)): one for `linux-x64`, one for `linux-arm64`, and `any`, which has no precompiled code. That one runs wherever .NET 11 does, but starts slower. Download and unpack one:

```sh
VERSION=v0.5.1
RID=linux-x64   # or linux-arm64, or any
curl -fLO https://github.com/bjoli/bjoc/releases/download/$VERSION/bjolang-$VERSION-$RID.tar.gz
curl -fLO https://github.com/bjoli/bjoc/releases/download/$VERSION/SHA256SUMS
sha256sum -c --ignore-missing SHA256SUMS
mkdir -p ~/.local
tar -xzf bjolang-$VERSION-$RID.tar.gz -C ~/.local
export PATH="$HOME/.local/bjolang-$VERSION-$RID/bjo:$PATH"
```

Add the `export` line (with the version expanded) to your shell profile if you want `bjo` on your `PATH` permanently.

Note that `bjo` compiles itself on its first run (which takes around 10 seconds), so the unpacked directory needs to be writable. Once that’s done, you can create and run a project:

```sh
mkdir hello && cd hello
bjo init
bjo run
```

### From source

Since the compiler is written in Bjolang, bootstrapping from source requires a release binary. `./bootstrap.sh` downloads the release listed in `bootstrap-version`, verifies its checksum, and uses it to build, test, and install the checkout (this takes a few minutes). On a platform without a tarball of its own it uses `any`.

```sh
git clone https://github.com/bjoli/bjoc.git
cd bjoc
./bootstrap.sh
bjo/bjo version
```

The repository uses SHA-256 object names, so you will need a recent version of git to clone it.

- `bin` symlinks to the active compiler under `installs/`, which is used to build the tree.
- `./install.sh` builds `HEAD` with the installed compiler, rebuilds it with itself, runs the tests, and installs the result (`./install.sh --rollback` reverts to the previous install).
- `bjo/bjo task test` builds the compiler in `src/` and runs the full test suite.
- `BJOLANG_COMPILER` overrides which compiler `bjo` and the helper scripts use (e.g. `src/main.exe`).

## What’s new compared to old Bjolang?

Nothing, really. Things have gotten faster. The compiler is faster. The repl is faster.

The old compiler did about 1500loc/s. These are the numbers for bjoc on a ryzen9 5900x, for clean builds, counting all lines (including comments and blank lines):

- Compiling itself (138k lines): 10.1s with 1 worker (13.6kloc/s), and 3.1s with the default 8 workers (44kloc/s).
- Best case: 25kloc/s with 1 worker, 113kloc/s with 8 and 120kloc/s with 12. This is a synthetic best-case project of 840k lines, where the modules import only the standard library and never have to wait for each other.

To put this in perspective, fsc compiles the old compiler (89k lines of F#) at 4.1kloc/s without parallel compilation, and at 6.3kloc/s with it.

This work is ongoing. Some of the design decisions of bjolang has made this harder than it had to be. The inlining of templates, and division between always-inlined traits and not-necessarily-but-most-often-inlined traits.

Fibers are faster too. For a while the new compiler used the runtime async of .NET 11, which made the compiler simpler, but made CML slower for things that actually suspend. Now it builds state machines again, as the old compiler did. `bench/service`, a sharded key-value store under load, takes about 200ms on all cores and 330ms on four. With the old compiler it took 254ms and 407ms.

The repl is worse, since the old dependency on the pretty terminal library was dropped.

## The repository

|                    |                                                                                      |
| ------------------ | ------------------------------------------------------------------------------------ |
| `src/`             | bjoc, the compiler                                                                   |
| `lib/std/`         | the standard library, documented in its `.bjodoc` files                              |
| `lib/text/`        | JSON, CSV, XML, bjodat, Markdown, text encodings and parser combinators              |
| `lib/samizdat/`    | samizdat, the markup this file is written in, and `bjo sz`                           |
| `lib/bjo/`         | `(bjo task)`, `(bjo docs)` and `(bjo modules)`, for tasks and tools                  |
| `bjo/`             | `bjo`: projects, packages, builds, tests, formatting, publishing, tasks              |
| `BjolangRuntime/`  | the runtime, in C#. `build_runtime.sh` publishes it to `runtime/`                    |
| `TestFiles/`       | the tests that `run_tests.py` runs                                                   |
| `tests/`           | slow tests (not run by `run_tests.py`)                                               |
| `run_tests.py`     | compiler test runner                                                                 |
| `run_bjo_tests.py` | `bjo` test runner                                                                    |
| `Docs/`            | design notes and documentation                                                       |
| `Examples/`        | example programs                                                                     |
| `bench/`           | benchmarks                                                                           |
| `tools/`           | the generators of the Unicode and Markdown tables                                    |
| `tasks.bjo`        | the tasks of `bjo task`: `build`, `test`, `bench`, `clean` and more                  |
| `install.sh`       | builds, tests and installs a commit                                                  |
| `bootstrap.sh`     | installs the release that `bootstrap-version` names, and builds the checkout with it |
| `release.sh`       | packs the installed compiler as a release                                            |
| `bjomode.el`       | Emacs mode for Bjolang (`samizdat-mode.el` is for samizdat)                          |

## License

Mozilla Public License 2.0, with an exception for compiled output. See `LICENSE`.
