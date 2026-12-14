# Bjolang

Bjolang is a Scheme-inspired, eager language for .NET with Hindley–Milner type inference, traits and ConcurrentML. What it is, the manual and the documentation of the standard library are on its homepage: [bjolang.koketteriet.se](https://bjolang.koketteriet.se).

This repository is all of it: the compiler (bjoc, written in Bjolang), the runtime, the standard library, the project tool `bjo`, and the tests.

## Installing

Bjolang needs .NET 11. Running programs needs the runtime. Building from source, publishing programs (`bjo publish`) and Native AOT need the SDK.

### From a release

A release is built for linux-x64. Download `bjolang-VERSION-linux-x64.tar.gz` and `SHA256SUMS` from [the releases](https://github.com/bjoli/bjoc/releases), then check and unpack the tarball:

```sh
sha256sum -c --ignore-missing SHA256SUMS
tar -xzf bjolang-VERSION-linux-x64.tar.gz -C ~/.local
export PATH="$HOME/.local/bjolang-VERSION-linux-x64/bjo:$PATH"
```

The first run of `bjo` builds `bjo` itself, which takes about 10 seconds, so the directory must be writable. After that:

```sh
mkdir hello && cd hello
bjo init
bjo run
```

### From source

The compiler is written in Bjolang, so a checkout starts from a release. `bootstrap.sh` downloads the release that `bootstrap-version` names and checks its sha256. The release then builds, tests and installs the checkout. This takes a few minutes.

```sh
git clone https://github.com/bjoli/bjoc.git
cd bjoc
./bootstrap.sh
bjo/bjo version
```

The repository uses SHA-256 object names, which needs a recent git to clone.

- `bin` is a link to the installed compiler, in `installs/`. The tree compiles with it.
- `./install.sh` builds the committed `HEAD` with the installed compiler, builds it again with itself, runs the tests, and installs it. `./install.sh --rollback` goes back to the install it replaced.
- `bjo/bjo task test` builds the compiler in `src/` and runs all the tests with it.
- `BJOLANG_COMPILER` names another compiler for `bjo` and the scripts, such as `src/main.exe`.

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
| `tests/`           | slow tests, which `run_tests.py` does not run                                        |
| `run_tests.py`     | the compiler’s tests                                                                 |
| `run_bjo_tests.py` | the tests of `bjo`                                                                   |
| `Docs/`            | design notes and documentation                                                       |
| `Examples/`        | example programs                                                                     |
| `bench/`           | benchmarks                                                                           |
| `tools/`           | the generators of the Unicode and Markdown tables                                    |
| `tasks.bjo`        | the tasks of `bjo task`: `build`, `test`, `bench`, `clean` and more                  |
| `install.sh`       | builds, tests and installs a commit                                                  |
| `bootstrap.sh`     | installs the release that `bootstrap-version` names, and builds the checkout with it |
| `release.sh`       | packs the installed compiler as a release                                            |
| `bjomode.el`       | an Emacs mode for Bjolang; `samizdat-mode.el` is one for samizdat                    |

## License

Mozilla Public License 2.0, with an exception for what the compiler puts into the programs it builds. See `LICENSE`.
