#!/usr/bin/env python3
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at http://mozilla.org/MPL/2.0/.
#
# As a special exception to the Mozilla Public License, version 2.0, if you
# compile your application source code and portions of this software are
# embedded into the generated object code or executable form as a normal
# consequence of the compilation process (such as inline functions,
# templates, generics, or macros), you may redistribute such embedded portions
# in such object code or executable form without complying with the source code
# availability requirements or notice obligations of Section 3 of the MPL 2.0.

import os
import sys
import json
import time
import fcntl
import shutil
import subprocess
import glob
import re
import hashlib
import tempfile
import itertools
import random
import argparse
import threading
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path

# Fix dotnet first-time use experience in read-only sandbox
os.environ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1"
os.environ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
os.environ["DOTNET_NOLOGO"] = "1"
os.environ["DOTNET_CLI_HOME"] = "/tmp"

# The installation the tests compile against: this tree, unless
# BJOLANG_HOME names another. An installed bjoc otherwise uses the standard
# library and runtime of its own install (install.sh in bjoc).
os.environ.setdefault("BJOLANG_HOME", str(Path(__file__).resolve().parent))

# Color definitions
RED = '\033[0;31m'
GREEN = '\033[0;32m'
YELLOW = '\033[0;33m'
BLUE = '\033[0;34m'
NC = '\033[0m' # No Color

def print_color(color, text):
    print(f"{color}{text}{NC}")

ap = argparse.ArgumentParser(
    description="Builds the compiler and the standard library, then runs the test suite.",
    epilog="With no options, everything runs.")
ap.add_argument("--only", choices=["programs"],
                help="programs: the numbered tests, the error, warning and raises tests, and "
                     "nothing that tests the toolchain. For a change to the standard library.")
ap.add_argument("--touching", action="append", default=[], metavar="MODULE",
                help="only the tests that import MODULE, directly or through another module. "
                     "MODULE is std/compress, '(std compress)' or a path to a .bjo file. "
                     "Repeatable, or comma-separated. Implies --only programs.")
ap.add_argument("--no-opt", action="store_true",
                help="compiles the tests with BJOLANG_NO_OPT=1, which skips the passes that only "
                     "make a program faster. A program must mean the same without them. The "
                     "standard library and the fixture libraries are built as usual. "
                     "Implies --only programs.")
ARGS = ap.parse_args()
TOUCHING = [m for arg in ARGS.touching for m in arg.split(",") if m.strip()]
NO_OPT = ARGS.no_opt
PROGRAMS_ONLY = ARGS.only == "programs" or bool(TOUCHING) or NO_OPT

print_color(BLUE, "=== Bjolang Optimized Parallel Test Runner (Python) ===")
print("")

MAX_JOBS = min(32, (os.cpu_count() or 8))

class CompilerSlots:
    """At most `n` batch compilers at once, whoever started them.

    - Batches of different kinds of test run at the same time (see "Run
      everything"), and each kind asks for MAX_JOBS compilers. A compiler
      holds a few hundred MB, and three kinds at once would be three times
      the cores.
    - A free slot goes to a waiter of priority 0 before one of priority 1.
      The numbered tests compile at 0: their programs still have to run
      after the compile, so the other batches fill in around them.
    """

    def __init__(self, n):
        self._free = n
        self._waiting = [0, 0]
        self._cond = threading.Condition()

    def acquire(self, priority):
        with self._cond:
            self._waiting[priority] += 1
            while self._free == 0 or any(self._waiting[p] for p in range(priority)):
                self._cond.wait()
            self._waiting[priority] -= 1
            self._free -= 1

    def release(self):
        with self._cond:
            self._free += 1
            self._cond.notify_all()


COMPILER_SLOTS = CompilerSlots(MAX_JOBS)

# Manage Lock
lock_fd = None
try:
    lock_fd = os.open(".test-lock", os.O_CREAT | os.O_RDWR)
    try:
        fcntl.flock(lock_fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        # On stderr, and flushed: stdout is block-buffered when it is redirected
        # to a file, so this message would sit in the buffer for as long as the
        # wait lasts — and a run blocked on the lock is then indistinguishable
        # from a run that has hung. Anything still holding the lock counts,
        # including a REPL left open in this working tree.
        print("Another test runner is using this working tree. Waiting for it...",
              file=sys.stderr, flush=True)
        fcntl.flock(lock_fd, fcntl.LOCK_EX)
except Exception as e:
    print_color(RED, f"Failed to acquire lock: {e}")
    sys.exit(1)

# Ensure dotnet subprocesses don't inherit the lock fd
os.set_inheritable(lock_fd, False)

# `build_compiler.sh` knows where the compiler is (the installed bjoc,
# bin/main.exe), and builds the runtime when anything it is made of is newer
# than it. It prints nothing when the runtime is current, which is how the
# output below knows whether anything was built. `BJOLANG_COMPILER`, when
# set, is the compiler the tests are built with instead, as it is for `bjo`.
COMPILER_DLL = Path(os.environ.get("BJOLANG_COMPILER")
                    or subprocess.run(["./build_compiler.sh", "--path"],
                                      capture_output=True, text=True, check=True).stdout.strip())

# The runtime the programs link: `runtime` in BJOLANG_HOME, else in this tree
# (build_runtime.sh).
RUNTIME_DIR = Path(os.environ.get("BJOLANG_HOME") or ".").resolve() / "runtime"



def built_hashes(path):
    """The MD5 of each of the `.exe`, `.dll` and `.pdb` built from `path`."""
    built = {}
    for ext in (".exe", ".dll", ".pdb"):
        f = Path(path).with_suffix(ext)
        if f.exists():
            built[ext] = hashlib.md5(f.read_bytes()).hexdigest()
    return built

print_color(BLUE, "Checking if the runtime needs rebuilding...")
result = subprocess.run(["./build_compiler.sh"], capture_output=True, text=True)
if result.returncode != 0:
    print_color(RED, "Runtime build failed!")
    print(result.stdout)
    print(result.stderr)
    sys.exit(1)
if result.stdout.strip():
    print_color(GREEN, "Runtime build succeeded.\n")
else:
    print_color(GREEN, "Runtime is up to date, skipping build.\n")

if not COMPILER_DLL.exists():
    print_color(RED, f"Could not find compiler binary at {COMPILER_DLL}")
    sys.exit(1)

# Create a temporary directory for logs in the workspace
LOG_DIR = Path("TestFiles/.test-logs")
if LOG_DIR.exists():
    shutil.rmtree(LOG_DIR)
LOG_DIR.mkdir(parents=True)


# --- Batchkompilering ---------------------------------------------------
#
# En kall kompilatorprocess kostar omkring en halv sekund innan den har gjort
# någonting alls — värdstart, JIT av frontenden, reflektion över körtidens
# assemblies — och omkring 70 ms per modul därefter. Sviten har närmare 400
# rotfiler att kompilera, så en process per fil betalar det första talet 400
# gånger.
#
# `--batch` lämnar över många filer till en process, som isolerar dem från
# varandra med `Session.isolated` och svarar med en JSON-rad per fil. Det som
# behövs här är alltså inte längre en kompilator per fil utan en per klunga.

_batch_seq = itertools.count()

def chunk(items, n):
    """Delar upp `items` i högst `n` listor, varvat så att de blir jämnstora."""
    buckets = [[] for _ in range(n)]
    for i, item in enumerate(items):
        buckets[i % n].append(item)
    return [b for b in buckets if b]

def compile_one(bjo_file, lib=False, debug=False):
    """Kompilerar en ensam fil, i formen ett batchsvar har.

    Reserv för filer som en batch inte hann svara om — en kompilator som dör
    mitt i tar med sig resten av sin klunga, och ett testfall som aldrig
    kördes ska inte kunna se ut som ett som gick igenom.
    """
    path = Path(bjo_file)
    cmd = ["dotnet", str(COMPILER_DLL)]
    if lib:
        cmd.append("--lib")
    if debug:
        cmd.append("--debug")
    cmd.append(str(path))

    res = subprocess.run(cmd, capture_output=True, text=True)

    artifact = ""
    for ext in (".exe", ".dll"):
        candidate = path.with_suffix(ext)
        if candidate.exists():
            artifact = str(candidate.resolve())
            break

    return {"file": str(path.resolve()), "status": res.returncode,
            "output": res.stdout + res.stderr, "artifact": artifact}

def batch_compile(files, lib=False, debug=False, if_stale=False, tag="batch", priority=1):
    """Kompilerar `files` i en kompilatorprocess.

    Ger en tabell från absolut sökväg till batchsvaret, så att den som frågade
    kan slå upp vilken fil som helst av dem den bad om oavsett hur den stavade
    sökvägen.

    Filerna går via `--files-from` snarare än som argument: listorna blir
    hundratals poster långa, och en fil på disk håller sig utanför skalets
    citeringsregler och argumentlängdsgräns.
    """
    files = [str(f) for f in files]
    if not files:
        return {}

    n = next(_batch_seq)
    list_file = LOG_DIR / f"{tag}_{n}.files"
    report_file = LOG_DIR / f"{tag}_{n}.report"
    list_file.write_text("\n".join(files) + "\n")

    cmd = ["dotnet", str(COMPILER_DLL), "--batch",
           "--files-from", str(list_file), "--report", str(report_file)]
    if lib:
        cmd.append("--lib")
    if debug:
        cmd.append("--debug")
    if if_stale:
        cmd.append("--if-stale")

    COMPILER_SLOTS.acquire(priority)
    try:
        proc = subprocess.run(cmd, capture_output=True, text=True)
    finally:
        COMPILER_SLOTS.release()

    results = {}
    if report_file.exists():
        for line in report_file.read_text().splitlines():
            if line.strip():
                entry = json.loads(line)
                results[entry["file"]] = entry

    # En batch som dog innan sista filen lämnar ett kortare svar än frågan.
    # Resten kompileras var för sig hellre än att rapporteras som något —
    # långsamt, men bara i det läget, och det är ett läge som annars göms.
    missing = [f for f in files if str(Path(f).resolve()) not in results]
    if missing:
        print_color(YELLOW,
                    f"  Batch '{tag}' answered for {len(results)}/{len(files)} files "
                    f"(exit {proc.returncode}); recompiling {len(missing)} individually.")
        for f in missing:
            results[str(Path(f).resolve())] = compile_one(f, lib=lib, debug=debug)

    return results

def batch_compile_parallel(chunks, lib=False, debug=False, if_stale=False, tag="batch", priority=1):
    """Kör en batch per klunga, klungorna samtidigt."""
    results = {}
    with ThreadPoolExecutor(max_workers=MAX_JOBS) as executor:
        futures = [executor.submit(batch_compile, c, lib=lib, debug=debug,
                                   if_stale=if_stale, tag=tag, priority=priority)
                   for c in chunks]
        for future in as_completed(futures):
            results.update(future.result())
    return results

def result_for(results, bjo_file):
    return results[str(Path(bjo_file).resolve())]

def remove_artifacts(bjo_file, extra=()):
    """Raderar det en kompilering av `bjo_file` lämnar efter sig."""
    path = Path(bjo_file)
    for suffix in (".exe", ".dll", ".bjoi", ".runtimeconfig.json", ".deps.json", ".pdb") + tuple(extra):
        path.with_suffix(suffix).unlink(missing_ok=True)


# Standard library
STD_DIR = Path("lib/std")
print_color(BLUE, "Checking the standard library...")
with open(LOG_DIR / "std.log", "w") as std_log:
    result = subprocess.run(["./build_std.sh"], stdout=std_log, stderr=subprocess.STDOUT)

if result.returncode != 0:
    print_color(RED, "Standard library build failed!")
    with open(LOG_DIR / "std.log") as f:
        print(f.read())
    sys.exit(1)

with open(LOG_DIR / "std.log") as f:
    std_out = f.read()
std_built = std_out.count("Built library:")
std_current = std_out.count("Up to date:")
print_color(GREEN, f"Standard library: {std_built} built, {std_current} already current.")

# --- Fixture libraries ---
#
# `--if-stale` ställer samma fråga som en import gör: finns det en aktuell
# `.dll`? Kompilatorn svarar på den redan, och svarar också på följdfrågan om
# vilken ordning de ska byggas i — den som är ett beroende till en annan byggs
# när den nås. Det som stod här förut var en egen kopia av båda: en
# regexavläsning av importerna och en vågschemaläggare ovanpå den.
print("")
INC_DIR = Path("TestFiles/inc")
FIXTURE_STAMP = INC_DIR / ".built-from"
fixtures_built = 0
fixtures_current = 0

def fixture_modules():
    """De filer i `inc` som är moduler snarare än inkluderade fragment."""
    modules = []
    for f in sorted(INC_DIR.glob("*.bjo")):
        content = f.read_text()
        if re.search(r'^[ \t]*\((export|def/macro|def/pattern|def/loop-clause|def/hash-extend)', content, re.MULTILINE):
            modules.append(f)
    return modules

def mtime(path):
    return path.stat().st_mtime if path.exists() else 0

def fixtures_possibly_stale(modules, moved):
    """Är det värt att starta en kompilator för att fråga ordentligt?

    Grovt med flit. Varje `.bjo` i katalogen räknas som indata till varenda
    fixtur, så en ändrad inkluderad fil väcker hela uppsättningen — det är
    kompilatorn som vet vilken av dem det faktiskt gällde, och den frågan är
    inte värd en process om ingenting alls har rört sig.
    """
    if moved:
        return True

    newest_input = max(
        [mtime(COMPILER_DLL)]
        + [mtime(f) for f in INC_DIR.glob("*.bjo")]
        + [mtime(d) for d in STD_DIR.glob("*.dll")]
    )

    for f in modules:
        dll = f.with_suffix(".dll")
        if not dll.exists() or newest_input > mtime(dll):
            return True

    return False

def build_fixture_libs():
    global fixtures_built, fixtures_current

    modules = fixture_modules()
    if not modules:
        return

    # Sökvägarna en modul byggdes mot står i dess `.dll`. Ett flyttat träd gör
    # dem alla fel på en gång, och ingen tidsstämpel säger det.
    try:
        moved = FIXTURE_STAMP.read_text().strip() != os.getcwd()
    except FileNotFoundError:
        moved = True

    if moved:
        for f in modules:
            remove_artifacts(f)

    if not fixtures_possibly_stale(modules, moved):
        fixtures_current = len(modules)
        return

    before = {f: mtime(f.with_suffix(".dll")) for f in modules}

    # En grafbyggnad: kompilatorn läser importerna och bygger det som är redo
    # parallellt, i stället för en batch som tar dem en i taget. Modulerna ges
    # som filer och inte som katalogen, eftersom `inc` också har fragment som
    # bara inkluderas och inte är moduler för sig.
    res = subprocess.run(["dotnet", str(COMPILER_DLL), "--build-graph"] + [str(f) for f in modules],
                         capture_output=True, text=True)
    if res.returncode != 0:
        print_color(RED, "Failed to build the fixture libraries")
        print(res.stdout + res.stderr)
        sys.exit(1)

    for f in modules:
        if mtime(f.with_suffix(".dll")) != before[f]:
            fixtures_built += 1
        else:
            fixtures_current += 1

    FIXTURE_STAMP.write_text(os.getcwd())

print_color(BLUE, f"Building fixture libraries in {INC_DIR}...")
build_fixture_libs()
print_color(GREEN, f"Fixture libraries: {fixtures_built} built, {fixtures_current} already current.")
print("")

# After the libraries: they are built as usual, and only the tests' own
# modules are compiled without the optimizations.
if NO_OPT:
    os.environ["BJOLANG_NO_OPT"] = "1"
    print_color(BLUE, "--no-opt: compiling the tests with BJOLANG_NO_OPT=1.")
    print("")


# --- Testfilerna ---
#
# Grupperade på trebokstavsprefix som förut, eftersom filer med samma prefix
# hör ihop och ska köras i ordning. Kompileringen sker däremot inte längre per
# grupp utan per klunga av grupper, i en batch var.

bjo_files = sorted(glob.glob("TestFiles/[0-9][0-9][0-9]_*.bjo"))
groups = {}
for f in bjo_files:
    groups.setdefault(os.path.basename(f)[:3], []).append(f)
prefixes = sorted(groups)

if not prefixes:
    print_color(RED, "No test files matching TestFiles/[0-9][0-9][0-9]_*.bjo found.")
    sys.exit(1)

ERROR_DIR = Path("TestFiles/errors")
WARNING_DIR = Path("TestFiles/warnings")
RAISES_DIR = Path("TestFiles/raises")
all_error_files = sorted(ERROR_DIR.glob("*.bjo")) if ERROR_DIR.exists() else []
all_warning_files = sorted(WARNING_DIR.glob("*.bjo")) if WARNING_DIR.exists() else []
all_raises_files = sorted(RAISES_DIR.glob("*.bjo")) if RAISES_DIR.exists() else []


def module_path(spec):
    """The .bjo file a --touching argument names: std/compress, (std compress),
    std compress, or a path."""
    s = spec.strip()
    if s.endswith(".bjo"):
        path = Path(s)
    else:
        parts = s.strip("()").replace("/", " ").split()
        path = Path("lib", *parts).with_suffix(".bjo")
    if not path.exists():
        print_color(RED, f"--touching {spec}: no module at {path}")
        sys.exit(2)
    return path.resolve()


def import_graph(files):
    """Each module's direct imports, as resolved paths, for `files` and what
    they import. Read from `--build-graph --dry-run`, which builds nothing."""
    res = subprocess.run(["dotnet", str(COMPILER_DLL), "--build-graph", "--dry-run"] + [str(f) for f in files],
                         capture_output=True, text=True)
    if res.returncode != 0:
        print_color(RED, "Could not read the import graph:")
        print(res.stdout + res.stderr)
        sys.exit(1)
    graph, current = {}, None
    for line in res.stdout.splitlines():
        entry = re.match(r'^[A-Z][^:]*: (.+)\.(?:dll|exe)$', line)
        if entry:
            current = Path(entry.group(1) + ".bjo").resolve()
            graph.setdefault(current, set())
            continue
        imports = re.match(r'^\s+imports (.+)$', line)
        if imports and current is not None:
            graph[current].update(Path(m).resolve() for m in imports.group(1).split(", "))
    return graph


def depends_on(graph, targets):
    """The modules that are one of `targets`, or import one, directly or not."""
    importers = {}
    for m, imports in graph.items():
        for d in imports:
            importers.setdefault(d, set()).add(m)
    found, todo = set(targets), list(targets)
    while todo:
        for m in importers.get(todo.pop(), ()):
            if m not in found:
                found.add(m)
                todo.append(m)
    return found


SELECTED = None
if TOUCHING:
    targets = {module_path(m) for m in TOUCHING}
    candidates = bjo_files + all_error_files + all_warning_files
    SELECTED = depends_on(import_graph(candidates), targets)


def selected(files):
    return list(files) if SELECTED is None else [f for f in files if Path(f).resolve() in SELECTED]


if SELECTED is not None:
    # A group runs whole, or not at all: its files are compiled in order.
    prefixes = [p for p in prefixes if selected(groups[p])]
    bjo_files = [f for p in prefixes for f in groups[p]]
    print_color(BLUE, f"--touching {', '.join(TOUCHING)}: {len(prefixes)} groups, "
                      f"{len(selected(all_error_files))} error and {len(selected(all_warning_files))} warning tests.")
error_files = selected(all_error_files)
warning_files = selected(all_warning_files)
raises_files = selected(all_raises_files)

# Hur länge ett testprogram får köra.
#
# Ett program som hänger hängde förut hela sviten: körningen har ingen egen
# tidsgräns, och de andra grupperna blir klara utan att någon sammanställning
# skrivs ut. Gränsen är per program och inte per grupp, eftersom en grupp är
# flera program i följd.
#
# Ett test som fungerar blir klart långt under den här gränsen, så det som
# tar längre tid har fastnat snarare än blivit långsamt.
RUN_TIMEOUT = 10

# Gränsen för de program som behöver en egen.
#
# - `623_plugin` startar kompilatorn fem gånger, en process i taget. Med en
#   kompilator som inte är förkompilerad tar det omkring 7 s på en ledig
#   maskin, och mer när resten av sviten kör samtidigt.
RUN_TIMEOUTS = {"623_plugin.bjo": 60}


def run_prefix_group(prefix, log_file, compiled):
    """Kör en grupps redan kompilerade program, i filordning."""
    for bjo_file in groups[prefix]:
        basename = os.path.basename(bjo_file)
        bjo_path = Path(bjo_file)
        exe_file = bjo_path.with_suffix(".exe")
        entry = result_for(compiled, bjo_file)

        with open(log_file, "a") as out:
            out.write(f"=== Compiling {basename} ===\n")
            out.write(entry["output"])

        if entry["status"] != 0:
            with open(log_file, "a") as out:
                out.write(f"FAIL_COMPILE: {basename}\n")
            return 1

        # Ingen `.exe` betyder att filen saknar `main` och byggdes som
        # bibliotek. Den har inget att köra, och det är ett godkänt utfall.
        if not exe_file.exists():
            with open(log_file, "a") as out:
                out.write(f"PASS_LIB: {basename}\n")
            continue

        with open(log_file, "a") as out:
            out.write(f"=== Running {basename} ===\n")

        input_file = bjo_path.with_suffix(".in")
        run_timeout = RUN_TIMEOUTS.get(basename, RUN_TIMEOUT)
        run_output_file = Path(f"{log_file}.run")
        if run_output_file.exists():
            run_output_file.unlink()

        with open(run_output_file, "w") as out:
            stdin = None
            if input_file.exists():
                stdin = open(input_file, "r")
            try:
                res = subprocess.run(["dotnet", str(exe_file)], stdin=stdin, stdout=out,
                                     stderr=subprocess.STDOUT, timeout=run_timeout)
            except subprocess.TimeoutExpired:
                # Programmet dödas av `subprocess.run` innan undantaget når
                # hit, så gruppen kan avslutas som vilket annat fel som helst.
                with open(log_file, "a") as log:
                    log.write(f"FAIL_RUN: {basename} (timed out after {run_timeout}s)\n")
                out.close()
                run_output_file.unlink()
                return 2
            finally:
                if stdin:
                    stdin.close()

        with open(run_output_file, "r") as run_out:
            run_content = run_out.read()

        with open(log_file, "a") as out:
            out.write(run_content)

        if res.returncode != 0:
            with open(log_file, "a") as out:
                out.write(f"FAIL_RUN: {basename}\n")
            run_output_file.unlink()
            return 2

        if "FAILURE:" in run_content:
            with open(log_file, "a") as out:
                out.write(f"FAIL_LOGIC: {basename}\n")
            run_output_file.unlink()
            return 3

        run_output_file.unlink()
        with open(log_file, "a") as out:
            out.write(f"PASS: {basename}\n")

    return 0

# --- Packages -----------------------------------------------------------
#
# Vad ett paket är: ett namn och en katalog. Det som provas här är att namnet
# bestämmer modulens identitet och katalogen bara var filen ligger — annars kan
# ett hämtat beroende inte byggas i två projekt, och ett delat byggcache är
# omöjligt senare.

def old_lib_namespace(path):
    """Namnrymdsregeln som gällde före paketen, kvar bara som facit.

    Kopian ligger här och inte i kompilatorn: kravet är att varje fil under
    `lib/` får exakt samma namn som förr, och ett facit som hämtas ur det som
    provas bevisar ingenting.
    """
    full = Path(path).resolve()
    directory = full.parent

    def ident_segment(s):
        s = s.replace(".", "_").replace("-", "_")
        cleaned = "".join(c if (c.isalnum() or c == "_") else "_" for c in s)
        return ("_" + cleaned) if cleaned[:1].isdigit() else cleaned

    lib_root = None
    walker = directory
    while True:
        if walker.name == "lib" and (walker / "std").is_dir():
            lib_root = walker
            break
        if walker.parent == walker:
            break
        walker = walker.parent

    if lib_root is None:
        return None

    relative = directory.relative_to(lib_root)
    segments = ["lib"] if str(relative) == "." else [ident_segment(p) for p in relative.parts]
    return "BjoMod." + ".".join(segments)


def run_package_tests():
    PKG_DIR = (LOG_DIR / "packages").resolve()
    p_total, p_failed = 0, 0
    p_failures = []

    def check_that(label, ok, detail=""):
        nonlocal p_total, p_failed
        p_total += 1
        if not ok:
            p_failed += 1
            p_failures.append(f"{label}: {detail}" if detail else label)

    def write(path, text):
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text)
        return path

    def compile_with(roots, source, *extra):
        cmd = ["dotnet", str(COMPILER_DLL)]
        if roots is not None:
            cmd += ["--roots", str(roots)]
        cmd += list(extra) + [str(source)]
        return subprocess.run(cmd, capture_output=True, text=True)

    def bjomod_strings(dll):
        """Varje `BjoMod.…`-sträng i en assembly, som byte-jämförelse.

        Assemblynamnet står i metadatan och läses riktigt med
        `AssemblyName.GetAssemblyName`, vilket kräver .NET. Här jämförs i
        stället alla namnsträngar assemblyn bär: är identiteten härledd ur
        sökvägen skiljer de sig mellan två kataloger, och är den härledd ur
        paketnamnet är de lika. Samma fråga, utan en .NET-process per test.
        """
        data = Path(dll).read_bytes()
        return set(re.findall(rb"BjoMod\.[A-Za-z0-9_.]+", data))

    PKG_DIR.mkdir(parents=True, exist_ok=True)

    # 1. Standardbiblioteket byter inte identitet.
    lib_checked = 0
    for bjo in sorted(Path("lib").rglob("*.bjo")):
        dll = bjo.with_suffix(".dll")
        if not dll.exists():
            continue
        expected = old_lib_namespace(bjo) + "." + bjo.stem.replace(".", "_").replace("-", "_")
        lib_checked += 1
        if expected.encode() not in dll.read_bytes():
            check_that("the standard library keeps its identity", False, f"{bjo} is no longer {expected}")
            break
    else:
        check_that("the standard library keeps its identity", lib_checked > 0,
                   "no built standard library to compare against")

    # 2. Samma paket i två kataloger är samma modul.
    core = '(import (std prelude))\n(export greet)\n(: greet (-> string string))\n(defun (greet who) (str "hello, " who))\n'
    loud = '(import (std prelude))\n(import "core.bjo")\n(export shout)\n(: shout (-> string string))\n(defun (shout who) (str (greet who) "!"))\n'
    app = '(import (std prelude))\n(import (relocpkg core))\n(import (relocpkg loud))\n(defun (main) (println (shout "x")) 0)\n'

    built = {}
    for where in ("a", "b"):
        base = PKG_DIR / f"reloc{where}"
        write(base / "src" / "core.bjo", core)
        write(base / "src" / "loud.bjo", loud)
        write(base / "app.bjo", app)
        write(base / "roots.bjo", '(roots (root (relocpkg) "src"))\n')
        res = compile_with(base / "roots.bjo", base / "app.bjo")
        built[where] = (res, base)

    if all(res.returncode == 0 for res, _ in built.values()):
        names = {w: bjomod_strings(base / "src" / "core.dll") for w, (_, base) in built.items()}
        check_that("a package relocated keeps its namespace and assembly name",
                   names["a"] == names["b"],
                   f"{sorted(names['a'] - names['b'])} against {sorted(names['b'] - names['a'])}")
        check_that("and that name is the package's, not the directory's",
                   b"BjoMod.relocpkg.core" in names["a"],
                   f"got {sorted(names['a'])}")

        # 3. En fil nådd på två sätt är en assembly.
        _, base = built["a"]
        check_that("one file reached two ways is one assembly",
                   len(list((base / "src").glob("core*.dll"))) == 1,
                   str(sorted(p.name for p in (base / "src").glob("*.dll"))))
        ran = subprocess.run(["dotnet", str(base / "app.exe")], capture_output=True, text=True)
        check_that("and the program linking it runs", ran.stdout == "hello, x!\n", ran.stdout + ran.stderr)

        # 12. Metadata namnger modulen, inte sökvägen.
        deps = (base / "src" / "loud.bjoi").read_bytes()
        check_that("a library records a dependency by module name",
                   b"(std prelude)" in deps,
                   "no module entry in the metadata")
        check_that("and not by the path it was built from",
                   str((Path("lib") / "std" / "prelude.dll").resolve()).encode() not in deps,
                   "an absolute path to the standard library survived")
    else:
        which = [w for w, (res, _) in built.items() if res.returncode != 0]
        check_that("a package relocated keeps its namespace and assembly name", False,
                   f"the package did not build in {which}: {built[which[0]][0].stdout[-400:]}")

    # 4. En import som inte går att lösa upp är ett fel, på formens rad.
    unresolved = PKG_DIR / "unresolved"
    write(unresolved / "src" / "there.bjo", '(import (std prelude))\n(export here)\n(: here (-> int))\n(defun (here) 1)\n')
    write(unresolved / "roots.bjo", '(roots (root (up) "src"))\n')
    for label, body, wanted in [
        ("an unknown package", '(import (std prelude))\n(import (nosuch core))\n(defun (main) 0)\n',
         "no package named (nosuch)"),
        ("a known package without the module", '(import (std prelude))\n(import (up nope))\n(defun (main) 0)\n',
         "has no nope.bjo"),
        ("a relative path that is not there", '(import (std prelude))\n(import "nowhere.bjo")\n(defun (main) 0)\n',
         "no such file: nowhere.bjo"),
    ]:
        source = write(unresolved / f"{wanted.split()[0]}_case.bjo", body)
        res = compile_with(unresolved / "roots.bjo", source)
        said = res.stdout + res.stderr
        check_that(f"{label} is refused", res.returncode != 0, "it compiled")
        check_that(f"{label} says what is missing", wanted in said, said[-300:])
        check_that(f"{label} points at the import form", ":2" in said, said[-300:])

    # 4b. Ett paketnamn är inte en modul: det finns ingenting kvar att lägga till
    # rotens katalog, så importen namnger en katalog och inte en fil.
    package_itself = write(unresolved / "package_itself.bjo",
                           '(import (std prelude))\n(import (up))\n(defun (main) 0)\n')
    res = compile_with(unresolved / "roots.bjo", package_itself)
    said = res.stdout + res.stderr
    check_that("importing a package name is refused", res.returncode != 0, "it compiled")
    check_that("and it says a package is not a module, and how to import one",
               "is a package, not a module" in said and "(up name)" in said, said[-300:])
    check_that("and it points at the import form", ":2" in said, said[-300:])

    # 5. Ett uttryckligt `.dll` i en import är fortfarande en assembly.
    explicit = PKG_DIR / "explicit"
    write(explicit / "prebuilt.bjo", '(import (std prelude))\n(export answer)\n(: answer (-> int))\n(defun (answer) 42)\n')
    lib_res = compile_with(None, explicit / "prebuilt.bjo", "--lib")
    write(explicit / "user.bjo", '(import (std prelude))\n(import "prebuilt.dll")\n(defun (main) (println (int->string (answer))) 0)\n')
    use_res = compile_with(None, explicit / "user.bjo")
    ran = subprocess.run(["dotnet", str(explicit / "user.exe")], capture_output=True, text=True) \
        if use_res.returncode == 0 else None
    check_that("an import naming a .dll outright still links it",
               lib_res.returncode == 0 and use_res.returncode == 0 and ran.stdout == "42\n",
               (use_res.stdout + use_res.stderr)[-300:])

    # 6. Längsta prefixet vinner.
    prefix = PKG_DIR / "prefix"
    write(prefix / "pa" / "b" / "c.bjo", '(import (std prelude))\n(export who)\n(: who (-> string))\n(defun (who) "pa")\n')
    write(prefix / "pab" / "c.bjo", '(import (std prelude))\n(export who)\n(: who (-> string))\n(defun (who) "pa-b")\n')
    write(prefix / "app.bjo", '(import (std prelude))\n(import (pa b c))\n(defun (main) (println (who)) 0)\n')
    write(prefix / "roots.bjo", '(roots (root (pa) "pa")\n       (root (pa b) "pab"))\n')
    res = compile_with(prefix / "roots.bjo", prefix / "app.bjo")
    ran = subprocess.run(["dotnet", str(prefix / "app.exe")], capture_output=True, text=True) \
        if res.returncode == 0 else None
    check_that("(pa b c) resolves into the (pa b) root",
               ran is not None and ran.stdout == "pa-b\n",
               (res.stdout + res.stderr)[-300:] if ran is None else ran.stdout)

    # 7. En fil som ett mer bestämt paket äger namnet på.
    write(prefix / "shadow.bjo", '(import (std prelude))\n(import "pa/b/c.bjo")\n(defun (main) (println (who)) 0)\n')
    res = compile_with(prefix / "roots.bjo", prefix / "shadow.bjo")
    said = res.stdout + res.stderr
    check_that("a shadowed file is refused", res.returncode != 0, "it compiled")
    check_that("and the message names both packages",
               "(pa)" in said and "(pa b)" in said and "c.bjo" in said,
               said[-300:])

    # 8. En katalog vid sidan av en rot hör inte till den.
    sibling = PKG_DIR / "sibling"
    write(sibling / "src2" / "m.bjo", '(import (std prelude))\n(export m)\n(: m (-> int))\n(defun (m) 1)\n')
    write(sibling / "src" / "main.bjo", '(import (std prelude))\n(import (sib m))\n(defun (main) 0)\n')
    write(sibling / "roots.bjo", '(roots (root (sib) "src"))\n')
    res = compile_with(sibling / "roots.bjo", sibling / "src" / "main.bjo")
    check_that("a root does not claim the directory beside it",
               res.returncode != 0 and "has no m.bjo" in (res.stdout + res.stderr),
               (res.stdout + res.stderr)[-300:])

    # 8b. En rot nådd under en annan stavning av samma katalog (en
    # bindmontering som /home och /var/home; här en symlänk) är samma paket.
    spelled = PKG_DIR / "spelled"
    write(spelled / "real" / "src" / "m.bjo", '(import (std prelude))\n(export m)\n(: m (-> int))\n(defun (m) 1)\n')
    write(spelled / "roots.bjo", '(roots (root (spell) "real/src"))\n')
    link = spelled / "link"
    if not link.is_symlink():
        link.symlink_to(spelled / "real", target_is_directory=True)
    (spelled / "real" / "src" / "m.dll").unlink(missing_ok=True)
    res = compile_with(spelled / "roots.bjo", link / "src" / "m.bjo")
    dll = spelled / "real" / "src" / "m.dll"
    check_that("a root reached by another spelling of its directory is the same package",
               res.returncode == 0 and dll.exists() and b"BjoMod.spell.m" in bjomod_strings(dll),
               (res.stdout + res.stderr)[-300:])

    # 9. Trasiga rotfiler.
    broken = PKG_DIR / "broken"
    write(broken / "src" / "m.bjo", '(import (std prelude))\n(export m)\n(: m (-> int))\n(defun (m) 1)\n')
    write(broken / "app.bjo", '(import (std prelude))\n(defun (main) 0)\n')
    for label, text, wanted in [
        ("a duplicate package name", '(roots (root (a) "src") (root (a) "src"))\n', "given a directory twice"),
        ("a standard-library name", '(roots (root (std) "src"))\n', "part of the standard library"),
        ("a directory that is not there", '(roots (root (a) "nope"))\n', "which is not a directory"),
    ]:
        roots = write(broken / f"{wanted.split()[0]}.roots.bjo", text)
        res = compile_with(roots, broken / "app.bjo")
        check_that(f"{label} in a roots file is refused, with exit code 1 and no crash",
                   res.returncode == 1 and wanted in (res.stdout + res.stderr),
                   (res.stdout + res.stderr)[-200:])

    # 10. Rotfilen är en indata i byggposten.
    _, base = built["a"]
    record = (base / "app.bjobuild")
    check_that("a build with --roots records the roots file",
               record.exists() and any(line.startswith("roots ") for line in record.read_text().splitlines()),
               record.read_text()[:200] if record.exists() else "no build record")

    # 11. Ett bortplockat beroende som metadatan namnger.
    gone = PKG_DIR / "gone"
    write(gone / "src" / "leaf.bjo", '(import (std prelude))\n(export leaf)\n(: leaf (-> int))\n(defun (leaf) 7)\n')
    write(gone / "src" / "mid.bjo", '(import (std prelude))\n(import (gone leaf))\n(export mid)\n(: mid (-> int))\n(defun (mid) (leaf))\n')
    write(gone / "app.bjo", '(import (std prelude))\n(import (gone mid))\n(defun (main) (println (int->string (mid))) 0)\n')
    write(gone / "roots.bjo", '(roots (root (gone) "src"))\n')
    first = compile_with(gone / "roots.bjo", gone / "app.bjo")

    if first.returncode == 0:
        # Bara `mid.dll` blir kvar: källan till båda är borta, så ingenting kan
        # byggas om, och det som läses är metadatans egen dependency.
        for leftover in ("leaf.bjo", "leaf.dll", "mid.bjo"):
            (gone / "src" / leftover).unlink()
        for leftover in ("app.exe", "app.bjobuild"):
            (gone / leftover).unlink(missing_ok=True)

        res = compile_with(gone / "roots.bjo", gone / "app.bjo")
        said = res.stdout + res.stderr
        check_that("a recorded dependency that is gone is an error", res.returncode != 0, "it compiled")
        check_that("and the error names the library and the dependency",
                   "mid.dll" in said and "(gone leaf)" in said,
                   said[-300:])
    else:
        check_that("a recorded dependency that is gone is an error", False,
                   f"the fixture did not build: {(first.stdout + first.stderr)[-300:]}")

    # 13. En katalog vars namn börjar med `_` håller det katalogen den står i
    # behåller för sig själv: importerbart under `src/`, och från projektets
    # `tests/` och `benches/`, men inte från något annat.
    private = PKG_DIR / "private"
    db = '(import (std prelude))\n(export lookup)\n(: lookup (-> int string))\n(defun (lookup id) (str "item " (int->string id)))\n'
    using = '(import (std prelude))\n(import (vis _lib db))\n(defun (main) (println (lookup 1)) 0)\n'
    write(private / "vis" / "src" / "_lib" / "db.bjo", db)
    write(private / "vis" / "src" / "web" / "routes.bjo",
          '(import (std prelude))\n(import (vis _lib db))\n(export route)\n(: route (-> string))\n(defun (route) (lookup 7))\n')
    write(private / "other" / "src" / "app.bjo",
          '(import (std prelude))\n(import (vis web routes))\n(defun (main) (println (route)) 0)\n')
    write(private / "roots.bjo", '(roots (root (vis) "vis/src") (root (other) "other/src"))\n')
    roots = private / "roots.bjo"

    for label, where, allowed, wanted in [
        ("a module beside the _ directory may import it", "vis/src/web/routes.bjo", True, ""),
        ("the project's tests may", "vis/tests/db-test.bjo", True, ""),
        ("the project's benches may", "vis/benches/db-bench.bjo", True, ""),
        ("another directory of the project may not", "vis/tools/peek.bjo", False,
         "'db.bjo' is in src/_lib/, so only modules under src/ may import it, and tools/peek.bjo is not one of them"),
        ("another package may not", "other/src/sneaky.bjo", False,
         "'db.bjo' is internal to the package (vis): it is in src/_lib/"),
    ]:
        source = private / where
        if not source.exists():
            write(source, using)
        res = compile_with(roots, source, "--check")
        said = res.stdout + res.stderr
        if allowed:
            check_that(label, res.returncode == 0, said[-300:])
        else:
            check_that(label, res.returncode != 0 and wanted in said and ":2" in said, said[-400:])

    # En `_`-katalog ovanför ett pakets rot är inte paketets: ett paket i
    # `deps/_vendor/` importeras som vilket annat, och dess egen `_lib` är
    # fortfarande dess egen.
    write(private / "deps" / "_vendor" / "vend" / "src" / "core.bjo",
          '(import (std prelude))\n(export vended)\n(: vended (-> int))\n(defun (vended) 3)\n')
    write(private / "deps" / "_vendor" / "vend" / "src" / "_lib" / "inner.bjo",
          '(import (std prelude))\n(export inner)\n(: inner (-> int))\n(defun (inner) 4)\n')
    write(private / "vendroots.bjo",
          '(roots (root (vis) "vis/src") (root (vend) "deps/_vendor/vend/src"))\n')
    write(private / "vis" / "src" / "vended.bjo",
          '(import (std prelude))\n(import (vend core))\n(defun (main) (println (int->string (vended))) 0)\n')
    write(private / "vis" / "src" / "vendinner.bjo",
          '(import (std prelude))\n(import (vend _lib inner))\n(defun (main) (println (int->string (inner))) 0)\n')
    res = compile_with(private / "vendroots.bjo", private / "vis" / "src" / "vended.bjo", "--check")
    check_that("a package under a _ directory of somebody else's is imported as any other",
               res.returncode == 0, (res.stdout + res.stderr)[-300:])
    res = compile_with(private / "vendroots.bjo", private / "vis" / "src" / "vendinner.bjo", "--check")
    check_that("and its own _lib is still its own",
               res.returncode != 0 and "internal to the package (vend)" in (res.stdout + res.stderr),
               (res.stdout + res.stderr)[-300:])

    # Det som en annan pakets offentliga modul använder av `_lib` är länkat,
    # inte importerat, och får vara det.
    res = compile_with(roots, private / "other" / "src" / "app.bjo")
    ran = subprocess.run(["dotnet", str(private / "other" / "src" / "app.exe")], capture_output=True, text=True) \
        if res.returncode == 0 else None
    check_that("a public module that uses its package's _lib links from another package",
               ran is not None and ran.stdout == "item 7\n",
               (res.stdout + res.stderr)[-300:] if ran is None else ran.stdout + ran.stderr)

    # 14. Ett paket, en katalog eller en fil får heta som ett reserverat ord i
    # C#. Modulens klass slås upp på tre sätt, och vart och ett provas:
    # - `tail-of` anropar sig själv, och når importören under modulens namn;
    # - makrot `quadruple` körs ur modulens assembly;
    # - prövningen `port` körs på en literal hos importören.
    reserved = PKG_DIR / "reserved"
    named = """(import (std prelude))
(import (std syntax-match))
(export count-from twice quadruple Port PortNumber port-number port->int)
(: tail-of (-> (-> %a bool) (List %a) (List %a)))
(defun (tail-of drop? xs)
  (match xs
    ((Cons x rest) #:when (drop? x) (tail-of drop? rest))
    (_ xs)))
(: big? (-> int bool))
(defun (big? n) (> n 3))
(: count-from (-> (List int) int))
(defun (count-from xs) (list-length (tail-of big? xs)))
(: twice (-> int int))
(defun (twice n) (* 2 n))
(def/macro (quadruple form inject compare)
  (syntax-match form
    ((_ e) #'(twice (twice ,e)))
    (bad (syntax-error bad "(quadruple e)"))))
(type (: PortNumber #:opaque (Record (: number int))))
(: port-number (-> int (Result string PortNumber)))
(defun (port-number n) (if (> n 0) (Ok (PortNumber (number n))) (Err "not a port")))
(def/grammar Port
  (Port (port (: number PortNumber)))
  (PortNumber (int #:check port-number)))
(: port->int (-> Port int))
(defun (port->int p) (record-ref (record-ref p number) number))
"""
    for label, where, spec, roots_text in [
        ("a package named after a reserved word", "src/lib.bjo", "(event lib)", '(roots (root (event) "src"))\n'),
        ("a directory of a package", "src/class/lib.bjo", "(res class lib)", '(roots (root (res) "src"))\n'),
        ("a file of a package", "src/base.bjo", "(res base)", '(roots (root (res) "src"))\n'),
        ("a directory in no package", "event/lib.bjo", '"event/lib.bjo"', None),
    ]:
        base = reserved / label.replace(" ", "_")
        write(base / where, named)
        write(base / "app.bjo", f"""(import (std prelude))
(import {spec})
(defun (main)
  (def (: p Port) '(port 80))
  (println (str (int->string (count-from (list 5 1 9))) " " (int->string (quadruple 5)) " "
                (int->string (port->int p))))
  0)
""")
        roots = write(base / "roots.bjo", roots_text) if roots_text else None
        res = compile_with(roots, base / "app.bjo")
        ran = subprocess.run(["dotnet", str(base / "app.exe")], capture_output=True, text=True) \
            if res.returncode == 0 else None
        check_that(f"{label} builds, and its macros and checks run",
                   ran is not None and ran.stdout == "2 20 80\n",
                   (res.stdout + res.stderr)[-300:] if ran is None else ran.stdout + ran.stderr)

    # - The same for a module of types alone. Nothing has loaded its assembly when
    #   the importer writes the types, so they are found by namespace. A trait or
    #   a function of the module would have loaded it.
    base = reserved / "types_alone"
    write(base / "base" / "core.bjo", """(export Point Shape)
(type (: Point (Record (: x int))))
(type (: Shape (Union (: Circle int) (: At Point))))
""")
    write(base / "app.bjo", """(import (std prelude))
(import (base core))
(export at)
(: at (-> int Shape))
(defun (at n) (At (Point (x n))))
(: x-of (-> Shape int))
(defun (x-of s) (match s ((At p) (record-ref p x)) ((Circle r) r)))
(defun (main) (println (int->string (x-of (at 3)))) 0)
""")
    res = compile_with(write(base / "roots.bjo", '(roots (root (base) "base"))\n'), base / "app.bjo")
    ran = subprocess.run(["dotnet", str(base / "app.exe")], capture_output=True, text=True) \
        if res.returncode == 0 else None
    check_that("the types of a package named after a reserved word, which exports no function",
               ran is not None and ran.stdout == "3\n",
               (res.stdout + res.stderr)[-300:] if ran is None else ran.stdout + ran.stderr)

    return "packages", p_total, p_failed, p_failures


def run_cutoff_rules(check_that, say):
    """Tidig avbrytning: en modul vars importer byggdes om med samma gränssnitt
    som den byggdes mot är aktuell. Det som inte får gå förlorat är det en
    importör ser utan att det står i metadatan — ett nyckelordsstandardvärde
    som C# kopierar in i anropen, och ett makro som kör kod medan importören
    kompileras.

    base ← mid ← top, och helper ← mac ← user där mac är ett makro som anropar
    helper. Ett eget träd, så att `--build-graph` på grafträdet inte når det.
    """
    CUT_DIR = (LOG_DIR / "cutoff").resolve()
    CUT_DIR.mkdir(parents=True, exist_ok=True)
    sources = {
        "base": '(export twice scaled)\n(: twice (-> int int))\n(defun (twice x) (* 2 x))\n'
                '(: scaled (-> int (#:by int) int))\n(defun (scaled n #:by 2) (* n by))\n',
        "mid": '(import "base.bjo")\n(export six)\n(: six (-> int))\n(defun (six) (scaled 3))\n',
        "top": '(import "mid.bjo")\n(export seven)\n(: seven (-> int))\n(defun (seven) (+ (six) 1))\n',
        "helper": '(export base-answer)\n(: base-answer (-> int))\n(defun (base-answer) 42)\n',
        "mac": '(import (std syntax-match))\n(import "helper.bjo")\n'
               '(def/macro (answer form inject compare)\n'
               '  (syntax-match form ((_) (SInt (int->string (base-answer))))))\n',
        "user": '(import "mac.bjo")\n(export val)\n(: val (-> int))\n(defun (val) (answer))\n',
        "inlined": '(export add-one)\n(: add-one (-> int int) #:inline)\n(defun (add-one x)\n  (+ x 1))\n',
        "grammar": '(export Port Conn conn-port limit)\n(type (: Port (Record (: number int))))\n'
                   '(: limit (-> int (Result string Port)))\n'
                   '(defun (limit n) (if (> n 100) (Err "too large") (Ok (Port (number n)))))\n'
                   '(def/grammar Conn (Conn (conn (: port Port))) (Port (int #:check limit)))\n'
                   '(: conn-port (-> Conn int))\n'
                   '(defun (conn-port c) (record-ref (record-ref c port) number))\n',
        "literal": '(import "grammar.bjo")\n(export nine)\n(: nine (-> int))\n'
                   "(defun (nine)\n  (def (: c Conn) '(conn 9))\n  (conn-port c))\n",
        "bounce": '(export bounce)\n(: bounce (-> (-> int int) int int int int int int int int int))\n'
                  '(defun (bounce k x a b c d e f g)\n'
                  '  (def/mutable sum 0)\n  (loop (:for i (range 0 3))\n'
                  '        (:do (set! sum (+ sum (* i (+ a b c d e f g))))\n'
                  '             (when (> sum 2000000000)\n               (println "large"))\n'
                  '             (when (< sum -2000000000)\n               (println "small"))))\n'
                  '  (+ 1 (k x)))\n',
        "looping": '(import "bounce.bjo")\n(export count-down)\n(: count-down (-> int int int))\n'
                   '(defun (count-down n acc)\n'
                   '  (if (= n 0) acc (bounce (fun (x) (count-down (- n 1) x)) acc 1 2 3 4 5 6 7)))\n',
        "caller": '(import "inlined.bjo")\n(export eight)\n(: eight (-> int))\n(defun (eight) (add-one 7))\n',
    }
    for name, text in sources.items():
        (CUT_DIR / f"{name}.bjo").write_text(text)
    app = CUT_DIR / "app.bjo"
    app.write_text('(import "top.bjo")\n(import "user.bjo")\n'
                   '(defun (main args) (println (int->string (seven))) (println (int->string (val))) 0)\n')

    def graph():
        return subprocess.run(["dotnet", str(COMPILER_DLL), "--build-graph",
                               *[str(CUT_DIR / f"{n}.bjo") for n in sources]],
                              capture_output=True, text=True)

    def built_here(res):
        return sorted(Path(line.split(": ", 1)[1]).stem
                      for line in res.stdout.splitlines()
                      if line.startswith("Built library: ")
                      and str(CUT_DIR) in str(Path(line.split(": ", 1)[1]).resolve()))

    def edit(name, old, new):
        time.sleep(0.01)
        path = CUT_DIR / f"{name}.bjo"
        text = path.read_text()
        assert old in text
        path.write_text(text.replace(old, new))

    def runs():
        compiled = subprocess.run(["dotnet", str(COMPILER_DLL), str(app)], capture_output=True, text=True)
        if compiled.returncode != 0:
            return say(compiled)
        return subprocess.run(["dotnet", str(app.with_suffix(".exe"))], capture_output=True, text=True).stdout

    first = graph()
    check_that("cutoff: a tree builds", first.returncode == 0 and built_here(first) == sorted(sources), say(first))

    edit("base", "(* 2 x)", "(+ x x)")
    body = graph()
    check_that("cutoff: a body edit rebuilds nothing above it", built_here(body) == ["base"], say(body))

    # En privat funktion före scaled flyttar scaleds rad i metodtabellen, men
    # inte dess standardvärde.
    edit("base", "(: scaled", "(: hidden (-> int int))\n(defun (hidden x) (- x 1))\n(: scaled")
    hidden = graph()
    check_that("cutoff: a new private function rebuilds nothing above it",
               built_here(hidden) == ["base"], say(hidden))

    # C# kopierar standardvärdet in i mid, så mid måste byggas om, och top
    # länkar base och läste dess metadata.
    edit("base", "#:by 2)", "#:by 3)")
    default = graph()
    check_that("cutoff: a changed keyword default rebuilds what calls it, two levels up",
               built_here(default) == ["base", "mid", "top"], say(default))
    check_that("cutoff: and the program sees the new default", runs() == "10\n42\n")

    # mac:s makro anropar helper medan user kompileras. mac byggs inte om,
    # men user måste.
    edit("helper", "42", "43")
    macro = graph()
    check_that("cutoff: a body a macro runs rebuilds what uses the macro",
               built_here(macro) == ["helper", "user"], say(macro))
    check_that("cutoff: and the program sees the new expansion", runs() == "10\n43\n")

    # Kontrollen i grammatiken körs medan literal kompileras, så
    # literal måste byggas om fast grammars gränssnitt är detsamma.
    edit("grammar", "(> n 100)", "(> n 50)")
    checked = graph()
    check_that("cutoff: a changed check of a grammar rebuilds what writes its literals",
               built_here(checked) == ["grammar", "literal"], say(checked))
    edit("grammar", "(> n 50)", "(> n 5)")
    refused = graph()
    check_that("cutoff: and a literal it now refuses is an error",
               refused.returncode != 0 and "too large" in refused.stdout + refused.stderr, say(refused))
    edit("grammar", "(> n 5)", "(> n 50)")
    graph()

    # looping och bounce anropar varandra sist, och looping skriver `tail.`
    # efter vad bounce kan nå. bounce är för stor för att kopieras dit, vilket
    # annars hade byggt om looping ändå. Med nio parametrar gör .NET inget svansanrop
    # på egen hand, så utan `tail.` tar stacken slut.
    edit("bounce", "(export bounce)\n",
         "(export bounce)\n(: hidden (-> (-> int int) int int))\n"
         "(defun (hidden k x)\n  (println \"hidden\")\n  (k x))\n")
    unseen = graph()
    check_that("cutoff: a tail call in a new private function rebuilds nothing above it",
               built_here(unseen) == ["bounce"], say(unseen))
    edit("bounce", "(+ 1 (k x))", "(k x)")
    reaching = graph()
    check_that("cutoff: a body that ends in a call of its callback rebuilds what calls it last",
               built_here(reaching) == ["bounce", "looping"], say(reaching))
    deep = CUT_DIR / "deep.bjo"
    deep.write_text('(import "looping.bjo")\n(defun (main) (println (int->string (count-down 1000000 7))))\n')
    subprocess.run(["dotnet", str(COMPILER_DLL), str(deep)], capture_output=True, text=True)
    ran = subprocess.run(["dotnet", str(deep.with_suffix(".exe"))], capture_output=True, text=True)
    check_that("cutoff: and a loop through both modules uses no stack", ran.stdout == "7\n",
               (ran.stdout + ran.stderr)[:200])
    remove_artifacts(deep, extra=(".bjobuild",))

    # caller har en kopia av add-ones kropp. Raderna i kroppen når bara
    # felsökningsinformationen, så flyttade rader bygger inte om caller, men
    # en ändrad kropp gör det.
    edit("inlined", "(defun (add-one x)\n", ";; A comment.\n(defun (add-one x)\n  ;; Another.\n")
    moved = graph()
    check_that("cutoff: moved lines in an inlined body rebuild nothing above it",
               built_here(moved) == ["inlined"], say(moved))
    edit("inlined", "(+ x 1)", "(+ x 2)")
    changed = graph()
    check_that("cutoff: a changed inlined body rebuilds what calls it",
               built_here(changed) == ["caller", "inlined"], say(changed))

    # Utan sin byggpost bedöms mid efter tidsstämplar, som förr.
    (CUT_DIR / "mid.bjobuild").unlink()
    edit("base", "(+ x x)", "(* x 2)")
    unrecorded = graph()
    check_that("cutoff: a module with no build record is judged by timestamps",
               built_here(unrecorded) == ["base", "mid"], say(unrecorded))

    # Ett gränssnitt i ett annat format, från en äldre eller nyare kompilator,
    # går inte att läsa: modulen byggs om fast inget är nyare.
    graph()
    record = CUT_DIR / "base.bjobuild"
    record.write_text(re.sub(r"(?m)^interface-format .*$", "interface-format 1.1", record.read_text()))
    foreign = graph()
    check_that("cutoff: an interface in another format is rebuilt",
               built_here(foreign)[:1] == ["base"], say(foreign))

    remove_artifacts(app, extra=(".bjobuild",))


def run_graph_tests():
    """`--build-graph`: att ordningen kommer ur importerna, att bara det som är
    inaktuellt byggs, att ett fel stoppar det som står ovanför och inget annat,
    och att det som byggs är samma sak som en ensam kompilering ger.

    Ett eget litet träd under `.test-logs`, så att inget annat i sviten rör det:
    a ← b ← c, och d för sig själv. Alla får preluden underförstått, så grafen
    når också in i standardbiblioteket — som redan är byggt och ska förbli
    orört.
    """
    GRAPH_DIR = (LOG_DIR / "graph").resolve()
    g_total, g_failed = 0, 0
    g_failures = []

    def check_that(label, ok, detail=""):
        nonlocal g_total, g_failed
        g_total += 1
        if not ok:
            g_failed += 1
            g_failures.append(f"{label}: {detail}" if detail else label)

    GRAPH_DIR.mkdir(parents=True, exist_ok=True)
    sources = {
        "a": '(export one)\n(: one (-> int))\n(defun (one) 1)\n',
        "b": '(import "a.bjo")\n(export two)\n(: two (-> int))\n(defun (two) (+ (one) 1))\n',
        "c": '(import "b.bjo")\n(export three)\n(: three (-> int))\n(defun (three) (+ (two) 1))\n',
        "d": '(export four)\n(: four (-> int))\n(defun (four) 4)\n',
    }
    for name, text in sources.items():
        (GRAPH_DIR / f"{name}.bjo").write_text(text)

    def graph(*extra):
        return subprocess.run(["dotnet", str(COMPILER_DLL), "--build-graph", *extra, str(GRAPH_DIR)],
                              capture_output=True, text=True)

    def built(res):
        """Namnen på det trädets moduler som byggdes, i den ordning de blev klara."""
        return [Path(line.split(": ", 1)[1]).stem
                for line in res.stdout.splitlines()
                if line.startswith("Built library: ") and str(GRAPH_DIR) in str(Path(line.split(": ", 1)[1]).resolve())]

    def say(res):
        return (res.stdout + res.stderr)[-400:]

    first = graph()
    order = built(first)
    check_that("a graph builds everything in it", first.returncode == 0 and sorted(order) == ["a", "b", "c", "d"],
               say(first))
    check_that("and in an order its imports allow",
               all(x in order for x in "abc") and order.index("a") < order.index("b") < order.index("c"),
               f"built in the order {order}")
    check_that("and leaves the standard library alone",
               "lib/std" not in "".join(l for l in first.stdout.splitlines() if l.startswith("Built")),
               say(first))

    again = graph()
    check_that("a graph with nothing changed builds nothing", again.returncode == 0 and built(again) == [],
               say(again))

    planned = graph("--dry-run")
    check_that("and a dry run says so", planned.returncode == 0 and "Would build" not in planned.stdout,
               say(planned))

    # En ändring i en kropp bygger om modulen och inget annat: det som
    # importerar den byggdes mot samma gränssnitt.
    time.sleep(0.01)
    a_body = sources["a"].replace("(defun (one) 1)", "(defun (one) 10)")
    (GRAPH_DIR / "a.bjo").write_text(a_body)
    edited = graph()
    check_that("an edit to a body rebuilds that module and nothing else",
               edited.returncode == 0 and built(edited) == ["a"], say(edited))

    # En ändring i gränssnittet når allt ovanför, och inget vid sidan om.
    time.sleep(0.01)
    (GRAPH_DIR / "a.bjo").write_text(a_body + '(export zero)\n(: zero (-> int))\n(defun (zero) 0)\n')
    widened = graph()
    check_that("an edit to an interface rebuilds what imports it, and nothing else",
               widened.returncode == 0 and sorted(built(widened)) == ["a", "b", "c"], say(widened))

    quiet = graph("--quiet")
    check_that("a quiet graph with nothing to do says nothing",
               quiet.returncode == 0 and quiet.stdout.strip() == "" and "Graph:" not in quiet.stderr, say(quiet))

    # `--deps-only` bygger det en fil importerar och inte filen: det `bjo`
    # gör före ett programs ingång, som sedan kompileras som program.
    time.sleep(0.01)
    (GRAPH_DIR / "a.bjo").write_text(a_body + '(export minus)\n(: minus (-> int))\n(defun (minus) -1)\n')
    below = subprocess.run(["dotnet", str(COMPILER_DLL), "--build-graph", "--deps-only", str(GRAPH_DIR / "c.bjo")],
                           capture_output=True, text=True)
    check_that("--deps-only builds what a file imports, and not the file",
               below.returncode == 0 and sorted(built(below)) == ["a", "b"], say(below))
    graph()

    # Det som byggdes länkar, och med det nya värdet.
    app = GRAPH_DIR / "app.bjo"
    app.write_text('(import "c.bjo")\n(defun (main args) (println (int->string (three))) 0)\n')
    compiled = subprocess.run(["dotnet", str(COMPILER_DLL), str(app)], capture_output=True, text=True)
    ran = subprocess.run(["dotnet", str(app.with_suffix(".exe"))], capture_output=True, text=True) \
        if compiled.returncode == 0 else None
    check_that("a program linking what the graph built runs, with the edit in it",
               ran is not None and ran.stdout == "12\n",
               ran.stdout if ran else say(compiled))
    remove_artifacts(app, extra=(".bjobuild",))
    app.unlink()

    # En arbetare bygger samma byte som en ensam kompilering.
    from_graph = (GRAPH_DIR / "b.dll").read_bytes()
    alone = subprocess.run(["dotnet", str(COMPILER_DLL), "--lib", str(GRAPH_DIR / "b.bjo")], capture_output=True, text=True)
    check_that("a module built by the graph is the same bytes as one compiled alone",
               alone.returncode == 0 and (GRAPH_DIR / "b.dll").read_bytes() == from_graph, say(alone))

    # Ett fel: det som importerar den felaktiga hoppas över, d byggs inte om.
    time.sleep(0.01)
    (GRAPH_DIR / "a.bjo").write_text(sources["a"].replace("(defun (one) 1)", '(defun (one) "not an int")'))
    broken = graph()
    check_that("a module that does not compile fails the graph", broken.returncode != 0, "it exited 0")
    check_that("and says which, with what the compiler said",
               "Failed to build" in broken.stdout and "a.bjo" in broken.stdout and "has the wrong type" in broken.stdout,
               say(broken))
    skipped = [l for l in broken.stdout.splitlines() if l.startswith("Skipped:")]
    check_that("and skips what imports it, naming the cause",
               len(skipped) == 2 and all("a.bjo" in l for l in skipped)
               and any("b.dll" in l for l in skipped) and any("c.dll" in l for l in skipped),
               "\n".join(skipped) or say(broken))
    check_that("and leaves what does not import it alone", "d" not in built(broken), say(broken))

    # En cykel: ingenting kan byggas först, och det sägs som en kedja.
    (GRAPH_DIR / "a.bjo").write_text('(import "c.bjo")\n' + sources["a"])
    cyclic = graph()
    check_that("an import cycle is refused", cyclic.returncode != 0 and built(cyclic) == [], say(cyclic))
    check_that("and named as a chain",
               "import each other" in cyclic.stdout and all(f"{n}.bjo" in cyclic.stdout for n in "abc"),
               say(cyclic))

    # --out-dir: all artifacts land under the output directory, leaving src/ clean (even read-only).
    out_proj = GRAPH_DIR / "outdir_proj"
    if out_proj.exists():
        for root_d, dirs_d, files_d in os.walk(out_proj):
            os.chmod(root_d, 0o755)
            for fn in files_d:
                os.chmod(Path(root_d) / fn, 0o644)
        shutil.rmtree(out_proj)
    (out_proj / "src" / "sub").mkdir(parents=True)
    (out_proj / "src" / "sub" / "helper.bjo").write_text(
        "(export double-it)\n(import (std prelude))\n(: (-> int int))\n(defun (double-it x) (* x 2))\n"
    )
    (out_proj / "src" / "lib.bjo").write_text(
        '(export greet)\n(import (std prelude))\n(import "sub/helper.bjo")\n'
        '(: (-> int string))\n(defun (greet n) (str "hi " (int->string (double-it n))))\n'
    )
    (out_proj / "src" / "main.bjo").write_text(
        '(import (std prelude))\n(import "lib.bjo")\n(defun (main) (println (greet 21)))\n'
    )
    out_dir = out_proj / ".bjo" / "build"
    out_env = dict(os.environ, BJOLANG_SERVE="0")
    out_compile = subprocess.run(
        ["dotnet", str(COMPILER_DLL), "--out-dir", str(out_dir), str(out_proj / "src" / "main.bjo")],
        capture_output=True, text=True, env=out_env,
    )
    src_files = sorted(str(p.relative_to(out_proj / "src")) for p in (out_proj / "src").rglob("*") if p.is_file())
    out_exe = out_dir / "src" / "main.exe"
    check_that("--out-dir builds multi-module program into out-dir",
               out_compile.returncode == 0 and out_exe.exists(), say(out_compile))
    check_that("--out-dir writes no artifacts beside sources",
               src_files == ["lib.bjo", "main.bjo", "sub/helper.bjo"], str(src_files))
    out_run = subprocess.run(["dotnet", str(out_exe)], capture_output=True, text=True) if out_exe.exists() else None
    check_that("--out-dir executable runs and resolves its libraries",
               out_run is not None and out_run.returncode == 0 and out_run.stdout == "hi 42\n",
               out_run.stdout + out_run.stderr if out_run else "no exe")
    out_recheck = subprocess.run(
        ["dotnet", str(COMPILER_DLL), "--build-graph", "--deps-only", "--out-dir", str(out_dir), str(out_proj / "src" / "main.bjo")],
        capture_output=True, text=True, env=out_env,
    )
    check_that("--out-dir staleness recognizes built imports as up to date",
               out_recheck.returncode == 0 and "0 built" in (out_recheck.stdout + out_recheck.stderr), say(out_recheck))
    # Read-only source directory compiles cleanly into --out-dir.
    shutil.rmtree(out_dir)
    for root_d, dirs_d, files_d in os.walk(out_proj / "src"):
        for fn in files_d:
            os.chmod(Path(root_d) / fn, 0o444)
        os.chmod(root_d, 0o555)
    try:
        ro_compile = subprocess.run(
            ["dotnet", str(COMPILER_DLL), "--out-dir", str(out_dir), str(out_proj / "src" / "main.bjo")],
            capture_output=True, text=True, env=out_env,
        )
        check_that("--out-dir builds from a read-only source directory",
                   ro_compile.returncode == 0 and out_exe.exists(), say(ro_compile))
    finally:
        for root_d, dirs_d, files_d in os.walk(out_proj / "src"):
            os.chmod(root_d, 0o755)
            for fn in files_d:
                os.chmod(Path(root_d) / fn, 0o644)
        shutil.rmtree(out_proj)

    return "graph", g_total, g_failed, g_failures


def run_pipeline_tests():
    """`--build-graph` på trådar, där en modul börjar på sina importers
    gränssnitt innan deras assemblyer är skrivna (`pipelined-build-design.org`).

    - Ett fel i en imports bakände, efter att den lämnat sitt gränssnitt
      vidare: det som importerar den hoppas över, utan filer, och byggs nästa
      gång. Likaså ett fel i en imports framände.
    - En ändrad signatur medan den gamla `.dll`:en finns kvar: en importör som
      också ändrats läser det nya gränssnittet, och en som inte ändrats byggs
      om och avvisas, i stället för att kallas aktuell. Det som byggs är samma
      byte som en byggnad utan pipelining ger.
    - En grammatik vars kontroll anropar en vanlig modul, och en literal i en
      modul som importerar grammatiken.

    Egna träd under `.test-logs`. `BJOC_GRAPH_WORKERS` sätts, eftersom ett
    litet träd annars byggs i en tråd, i följd.
    """
    PIPE_DIR = (LOG_DIR / "pipeline").resolve()
    GRAMMAR_DIR = (LOG_DIR / "pipeline-grammar").resolve()
    p_total, p_failed = 0, 0
    p_failures = []

    def check_that(label, ok, detail=""):
        nonlocal p_total, p_failed
        p_total += 1
        if not ok:
            p_failed += 1
            p_failures.append(f"{label}: {detail}" if detail else label)

    for d in (PIPE_DIR, GRAMMAR_DIR):
        shutil.rmtree(d, ignore_errors=True)
        d.mkdir(parents=True)

    # Med en rotfil, som bjoc:s eget träd: då söker emit också bland
    # rotens assemblyer (`load-type`).
    for tree, root in ((PIPE_DIR, "pipe"), (GRAMMAR_DIR, "gram")):
        (tree / ".bjo").mkdir()
        (tree / ".bjo" / "roots").write_text(f'(roots\n  (root ({root}) "{tree}"))\n')

    def graph(tree, pipeline=True):
        env = dict(os.environ, BJOC_GRAPH_WORKERS="4", BJOC_GRAPH_TRACE="1")
        if not pipeline:
            env["BJOC_GRAPH_PIPELINE"] = "0"
        return subprocess.run(["dotnet", str(COMPILER_DLL), "--build-graph", "--roots", str(tree / ".bjo" / "roots"),
                               str(tree)],
                              capture_output=True, text=True, env=env)

    def built(res, tree):
        return sorted(Path(line.split(": ", 1)[1]).stem
                      for line in res.stdout.splitlines()
                      if line.startswith("Built library: ")
                      and str(tree) in str(Path(line.split(": ", 1)[1]).resolve()))

    def events(res):
        """Spårets händelser för trädets moduler: (händelse, modul), i ordning."""
        out = []
        for line in res.stderr.splitlines():
            m = re.match(r"graph \d+ ms (\w+) (?:\d+ ms )?(\S+)$", line)
            if m:
                out.append((m.group(1), Path(m.group(2)).stem))
        return out

    def before(res, first, then):
        """Om händelsen `first` kom före `then` i spåret."""
        ev = events(res)
        return first in ev and then in ev and ev.index(first) < ev.index(then)

    def say(res):
        return (res.stdout + res.stderr)[-600:]

    def write(tree, name, text):
        time.sleep(0.01)
        (tree / f"{name}.bjo").write_text(text)

    # a ← b ← c, och d för sig själv. a har många funktioner, så att dess
    # bakände pågår en stund efter att den lämnat sitt gränssnitt vidare.
    filler = "".join(f"(: f{i} (-> int int))\n(defun (f{i} x) (+ x {i}))\n" for i in range(300))
    # `with-flag` är generisk och sätter en parameter i a:s modulklass. a:s
    # emit slår då upp sin egen klass, som inte får läsas från den gamla
    # a.dll: den blev kvar i processen, och b byggdes mot den.
    a_ok = ('(export one with-flag)\n(: one (-> int))\n(defun (one) 1)\n'
            '(: table (List int))\n(def table (list 1))\n'
            '(: flag (Param bool))\n(def flag (make-parameter #f))\n'
            '(: with-flag (-> (-> %x) %x))\n(defun (with-flag f) (parameterize ((flag #t)) (f)))\n' + filler)
    # En yield i en try med catch avvisas först i bakänden.
    a_back = a_ok + '(defun (bad)\n  (seq (try (yield 1) #:catch (System.Exception))))\n'
    b_src = '(import "a.bjo")\n(export two)\n(: two (-> int))\n(defun (two) (+ (one) 1))\n'
    c_src = '(import "b.bjo")\n(export three)\n(: three (-> int))\n(defun (three) (+ (two) 1))\n'
    for name, text in (("a", a_back), ("b", b_src), ("c", c_src),
                       ("d", '(export four)\n(: four (-> int))\n(defun (four) 4)\n')):
        write(PIPE_DIR, name, text)

    broken = graph(PIPE_DIR)
    check_that("a module whose back end fails fails the graph",
               broken.returncode != 0 and "a yield inside a try with a catch" in broken.stdout, say(broken))
    check_that("and its importer started on its interface first",
               before(broken, ("start", "b"), ("end", "a")), str(events(broken)))
    skipped = [l for l in broken.stdout.splitlines() if l.startswith("Skipped:")]
    check_that("and what imports it is skipped, naming the cause",
               len(skipped) == 2 and all("a.bjo" in l for l in skipped)
               and any("b.dll" in l for l in skipped) and any("c.dll" in l for l in skipped),
               "\n".join(skipped) or say(broken))
    check_that("with no file of theirs written",
               not any((PIPE_DIR / f"{n}.{x}").exists() for n in "abc" for x in ("dll", "bjoi")),
               str(sorted(p.name for p in PIPE_DIR.iterdir())))
    check_that("and what does not import it is built", built(broken, PIPE_DIR) == ["d"], say(broken))

    write(PIPE_DIR, "a", a_ok)
    fixed = graph(PIPE_DIR)
    check_that("the next build builds them",
               fixed.returncode == 0 and built(fixed, PIPE_DIR) == ["a", "b", "c"], say(fixed))

    # Ett fel i framänden: inget har lämnats vidare, så inget som importerar
    # den börjar, och dess filer från förra byggnaden står kvar.
    kept = {n: (PIPE_DIR / f"{n}.dll").read_bytes() for n in "bc"}
    write(PIPE_DIR, "a", a_ok.replace("(defun (one) 1)", '(defun (one) "not an int")'))
    early = graph(PIPE_DIR)
    check_that("a module whose front end fails starts none of its importers",
               early.returncode != 0 and "has the wrong type" in early.stdout
               and ("start", "b") not in events(early) and ("start", "c") not in events(early), say(early))
    check_that("and leaves their files alone",
               all((PIPE_DIR / f"{n}.dll").read_bytes() == kept[n] for n in "bc"), say(early))
    write(PIPE_DIR, "a", a_ok)
    check_that("and is built once it compiles", graph(PIPE_DIR).returncode == 0)

    # En ny signatur, med b ändrad i samma byggnad: b måste läsa a:s nya
    # gränssnitt från tavlan, inte det gamla från a.dll.
    a_wide = a_ok.replace("(: one (-> int))\n(defun (one) 1)", "(: one (-> int int))\n(defun (one x) (+ x 1))")
    write(PIPE_DIR, "a", a_wide)
    write(PIPE_DIR, "b", b_src.replace("(one)", "(one 5)"))
    widened = graph(PIPE_DIR)
    check_that("an importer edited with its import reads the import's new interface",
               widened.returncode == 0 and built(widened, PIPE_DIR) == ["a", "b", "c"], say(widened))
    pipelined = {n: (PIPE_DIR / f"{n}.dll").read_bytes() for n in "abc"}
    for n in "abc":
        write(PIPE_DIR, n, (PIPE_DIR / f"{n}.bjo").read_text())
    plain = graph(PIPE_DIR, pipeline=False)
    check_that("and builds the same bytes as a build without pipelining",
               plain.returncode == 0 and built(plain, PIPE_DIR) == ["a", "b", "c"]
               and all((PIPE_DIR / f"{n}.dll").read_bytes() == pipelined[n] for n in "abc"),
               [n for n in "abc" if (PIPE_DIR / f"{n}.dll").read_bytes() != pipelined[n]] or say(plain))

    # En ny signatur, med b oändrad: b är inaktuell och måste byggas om mot
    # det nya gränssnittet, och avvisas.
    write(PIPE_DIR, "a", a_wide.replace("(: one (-> int int))\n(defun (one x) (+ x 1))",
                                        '(: one (-> int string))\n(defun (one x) "one")'))
    narrowed = graph(PIPE_DIR)
    check_that("an importer not edited is rebuilt against the new interface, and rejected",
               narrowed.returncode != 0 and "Failed to build" in narrowed.stdout and "b.bjo" in narrowed.stdout
               and not any(l.startswith("Up to date: ") and l.endswith("/b.dll")
                           for l in narrowed.stdout.splitlines()), say(narrowed))

    # chk är en vanlig modul: gram börjar på dess gränssnitt. gram har en
    # kontroll, så user väntar tills gram är byggd, och kontrollen anropar
    # chk när user kompileras.
    write(GRAMMAR_DIR, "chk",
          '(export port-problem)\n'
          '(: (-> int (Option string)))\n'
          '(defun (port-problem n)\n'
          '  (if (and (>= n 0) (<= n 65535))\n'
          '      None\n'
          '      (Some (str "a port is from 0 to 65535, and this is " (int->string n)))))\n')
    write(GRAMMAR_DIR, "gram",
          '(import "chk.bjo")\n'
          '(export Conn Port port conn-port)\n'
          '(type (: Port #:opaque (Record (: number int))))\n'
          '(: (-> int (Result string Port)))\n'
          '(defun (port n)\n'
          '  (match (port-problem n)\n'
          '    ((Some why) (Err why))\n'
          '    (None (Ok (Port (number n))))))\n'
          '(def/grammar Conn (Conn (conn (: port Port))) (Port (int #:check port)))\n'
          '(: (-> Conn int))\n'
          '(defun (conn-port c) (record-ref (record-ref c port) number))\n')
    user_src = ('(import "gram.bjo")\n(export remote-port)\n(: (-> int))\n'
                '(defun (remote-port)\n  (def (: c Conn) \'(conn 8080))\n  (conn-port c))\n')
    write(GRAMMAR_DIR, "user", user_src)
    checked = graph(GRAMMAR_DIR)
    check_that("a grammar check that calls a module built on its interface runs",
               checked.returncode == 0 and built(checked, GRAMMAR_DIR) == ["chk", "gram", "user"], say(checked))
    check_that("and the module with the check waits until it is built",
               before(checked, ("end", "gram"), ("start", "user")), str(events(checked)))
    write(GRAMMAR_DIR, "user", user_src.replace("8080", "70000"))
    refused = graph(GRAMMAR_DIR)
    check_that("and rejects a literal with the import's message",
               refused.returncode != 0 and "a port is from 0 to 65535, and this is 70000" in refused.stdout,
               say(refused))

    return "pipeline", p_total, p_failed, p_failures


def run_stub_tests():
    """Att en moduls framände bara läser sina importers gränssnitt, inte
    deras assemblyer, som en byggnad med pipelining kräver
    (`pipelined-build-design.org`).

    - Bygger en kopia av bjoc:s `src` under `.test-logs/stubs`.
    - Kör steget `checks`, som slutar före `module-ir`, på varje källfil.
    - Byter varje modul vars kod inte körs i det som importerar den
      (`RUNS-CODE 0`) mot en stubbe med samma namn, version och MVID, men
      inga typer (`tools/stubdll.bjo`), och kör `checks` igen.
    - Båda körningarna ska ge samma utdata. En ny läsning av en importerad
      assembly i framänden syns här, och inte som en kapplöpning i en
      byggnad med pipelining.
    """
    STUB_DIR = (LOG_DIR / "stubs").resolve()
    s_total, s_failed = 0, 0
    s_failures = []

    def check_that(label, ok, detail=""):
        nonlocal s_total, s_failed
        s_total += 1
        if not ok:
            s_failed += 1
            s_failures.append(f"{label}: {detail}" if detail else label)

    def say(res):
        return (res.stdout + res.stderr)[-600:]

    shutil.rmtree(STUB_DIR, ignore_errors=True)
    (STUB_DIR / "tool").mkdir(parents=True)
    (STUB_DIR / ".bjo").mkdir()
    shutil.copytree("src", STUB_DIR / "src", ignore=lambda d, names: [n for n in names
                                                                       if not n.endswith(".bjo")
                                                                       and not (Path(d) / n).is_dir()])
    shutil.copy("manifest.bjodat", STUB_DIR)
    roots = STUB_DIR / ".bjo" / "roots"
    roots.write_text(f'(roots\n  (root (bjoc) "{STUB_DIR / "src"}"))\n')
    sources = sorted(str(p.relative_to(STUB_DIR)) for p in (STUB_DIR / "src").rglob("*.bjo"))

    def bjoc(*args):
        return subprocess.run(["dotnet", str(COMPILER_DLL), *args], cwd=STUB_DIR, capture_output=True, text=True)

    built = bjoc("--build-graph", "--quiet", "--deps-only", "--roots", str(roots), "src/main.bjo")
    check_that("the copy of bjoc's sources builds", built.returncode == 0, say(built))
    shutil.copy("tools/stubdll.bjo", STUB_DIR / "tool")
    tool = subprocess.run(["dotnet", str(COMPILER_DLL), "stubdll.bjo"], cwd=STUB_DIR / "tool",
                          capture_output=True, text=True)
    check_that("tools/stubdll.bjo compiles", tool.returncode == 0, say(tool))
    if s_failed:
        return "stubs", s_total, s_failed, s_failures

    real = bjoc("--roots", str(roots), "checks", *sources)
    check_that("checks passes on every module with its imports' assemblies",
               real.returncode == 0 and real.stdout.count("\nCHECKED\n") == len(sources), say(real))

    dlls = sorted(str(p.relative_to(STUB_DIR)) for p in (STUB_DIR / "src").rglob("*.dll"))
    meta = bjoc("metadata", *dlls)
    flags = re.findall(r"^RUNS-CODE (\d)$", meta.stdout, re.M)
    check_that("each module's interface says whether its code runs in an importer",
               meta.returncode == 0 and len(flags) == len(dlls), say(meta))
    plain = [d for d, f in zip(dlls, flags) if f == "0"]
    stubbed = subprocess.run(["dotnet", str(STUB_DIR / "tool" / "stubdll.exe"), *plain], cwd=STUB_DIR,
                             capture_output=True, text=True)
    check_that("the stubs are written", stubbed.returncode == 0 and plain != [], say(stubbed))

    stubs = bjoc("--roots", str(roots), "checks", *sources)
    check_that("checks gives the same result with stubs for those imports",
               stubs.returncode == 0 and stubs.stdout == real.stdout,
               next((f"first difference at line {i + 1}: {a!r} / {b!r}"
                     for i, (a, b) in enumerate(zip(real.stdout.splitlines(), stubs.stdout.splitlines())) if a != b),
                    say(stubs)))

    return "stubs", s_total, s_failed, s_failures


def run_cutoff_tests():
    """`run_cutoff_rules` som en egen fas. Dess träd är skilt från grafträdet,
    så de två körs samtidigt. Räknas in i grafbyggenas summa."""
    c_total, c_failed = 0, 0
    c_failures = []

    def check_that(label, ok, detail=""):
        nonlocal c_total, c_failed
        c_total += 1
        if not ok:
            c_failed += 1
            c_failures.append(f"{label}: {detail}" if detail else label)

    def say(res):
        return (res.stdout + res.stderr)[-400:]

    run_cutoff_rules(check_that, say)
    return "cutoff", c_total, c_failed, c_failures


def run_stale_library_tests():
    """A program compiled when modules of the library have changed: a module that
    is not rebuilt yet must not be loaded, for the ones built after it would be
    compiled against it (`expect-builds!` in src/board.bjo).

    In a copy of the library, `core` is changed, so that it is compiled while
    the old `prelude` is still there, and `bytestring` gets a function that
    `path` calls through an inlined one."""
    home = (LOG_DIR / "stale-library").resolve()
    shutil.rmtree(home, ignore_errors=True)
    for part in ("lib", "runtime"):
        shutil.copytree(Path(os.environ["BJOLANG_HOME"]) / part, home / part)

    def edit(name, old, new, more=""):
        path = home / "lib" / "std" / "prelude" / f"{name}.bjo"
        text = path.read_text()
        assert text.count(old) == 1
        path.write_text(text.replace(old, new) + more)

    app = home / "app.bjo"
    app.write_text('(defun (main) (println "it runs") 0)\n')

    def compiled():
        return subprocess.run(["dotnet", str(COMPILER_DLL), str(app)], capture_output=True, text=True,
                              env={**os.environ, "BJOLANG_HOME": str(home), "BJOLANG_SERVE": "0"})

    failures = []
    before = compiled()
    edit("core", ";; First, and before the includes.", ";; Changed. First, and before the includes.")
    edit("bytestring", "(raise (bad-index who b i))", "(raise (other-index who b i))",
         "\n(: (-> string ByteString int Exception) #:no-inline)\n"
         "(defun (other-index who b i) (bad-index who b i))\n")
    after = compiled()
    for label, res in (("a program compiles against a copy of the library", before),
                       ("and again when modules of the library have changed", after)):
        if res.returncode != 0:
            failures.append(f"{label}: {(res.stdout + res.stderr)[-600:]}")
    ran = subprocess.run(["dotnet", str(app.with_suffix(".exe"))], capture_output=True, text=True)
    if ran.stdout != "it runs\n":
        failures.append(f"and the program runs: {(ran.stdout + ran.stderr)[-400:]}")
    shutil.rmtree(home, ignore_errors=True)
    return "stale library", 3, len(failures), failures


# --- Error tests ---
# Must be rejected, by Bjolang, and for the reason the file states.

def judge_error_test(bjo_file, entry):
    if entry["status"] == 0:
        return "FAIL", "compiled successfully, but was expected to be rejected"

    # Ett program som bara C#-kompilatorn avvisar har Bjolang släppt
    # igenom: felet gäller kod som användaren aldrig skrev.
    if re.search(r'\berror CS\d+', entry["output"]):
        return "FAIL", "rejected by the C# compiler, not by Bjolang"

    # `EXPECT-ERROR` säger inte bara att filen ska avvisas utan varför.
    # En fil som avvisas av något annat skäl än det angivna är ett
    # felmeddelande som slutat gälla, inte ett test som går igenom.
    for line in bjo_file.read_text().splitlines():
        match = re.match(r'^\s*;;\s*EXPECT-ERROR:\s*(.*)', line)
        if match:
            expected = match.group(1).strip()
            if expected and expected not in entry["output"]:
                return "FAIL", f"rejected, but not for the stated reason. Expected to find: {expected}"

        # `EXPECT-NO-ERROR` säger vad avvisandet *inte* får skylla på. En
        # deklaration som inte gick att kontrollera binder en platshållare,
        # och det som anropar den ska därför tiga — ett kaskadfel är det
        # första felet berättat en gång till, per anropare.
        match = re.match(r'^\s*;;\s*EXPECT-NO-ERROR:\s*(.*)', line)
        if match:
            unwanted = match.group(1).strip()
            if unwanted and unwanted in entry["output"]:
                return "FAIL", f"rejected, but also reported what it should have suppressed: {unwanted}"

    return "PASS", ""


def run_error_tests():
    rejected = batch_compile_parallel(chunk(error_files, MAX_JOBS), tag="errors")
    total, failed, failures = 0, 0, []
    for bjo_file in error_files:
        entry = result_for(rejected, bjo_file)
        remove_artifacts(bjo_file)
        verdict, reason = judge_error_test(bjo_file, entry)
        total += 1
        if verdict != "PASS":
            failed += 1
            failures.append(f"{bjo_file.name}: {reason}")
    return "errors", total, failed, failures

# --- Warning tests ---
# Must compile, and say what the file states.

def judge_warning_test(bjo_file, entry):
    if entry["status"] != 0:
        return "FAIL", "was expected to compile, and did not"

    for line in bjo_file.read_text().splitlines():
        match = re.match(r'^\s*;;\s*EXPECT-WARNING:\s*(.*)', line)
        if match:
            expected = match.group(1).strip()
            if expected and expected not in entry["output"]:
                return "FAIL", f"compiled, but said nothing about it. Expected to find: {expected}"

        match = re.match(r'^\s*;;\s*EXPECT-NO-WARNING:\s*(.*)', line)
        if match:
            unwanted = match.group(1).strip()
            if unwanted and unwanted in entry["output"]:
                return "FAIL", f"warned where it should have kept quiet: {unwanted}"

    return "PASS", ""


def run_warning_tests():
    # In chunks, as the error tests are, so that the files compile in parallel.
    warned = batch_compile_parallel(chunk(warning_files, MAX_JOBS), tag="warnings")
    total, failed, failures = 0, 0, []
    for bjo_file in warning_files:
        entry = result_for(warned, bjo_file)
        remove_artifacts(bjo_file)
        verdict, reason = judge_warning_test(bjo_file, entry)
        total += 1
        if verdict != "PASS":
            failed += 1
            failures.append(f"{bjo_file.name}: {reason}")
    return "warnings", total, failed, failures

# --- Raises tests ---
# Compiled with --raises, and the report says what the file states. Spaces
# are compared as one, since the report pads its columns.

def squash(text):
    return re.sub(r'[ \t]+', ' ', text)

def judge_raises_test(bjo_file, status, output):
    if status != 0:
        return f"was expected to compile, and did not:\n{output[-1500:]}"
    report = squash(output)
    for line in bjo_file.read_text().splitlines():
        match = re.match(r'^\s*;;\s*EXPECT-RAISES:\s*(.*)', line)
        if match and squash(match.group(1).strip()) not in report:
            return f"the report does not have: {match.group(1).strip()}\n{output[-1500:]}"
        match = re.match(r'^\s*;;\s*EXPECT-NO-RAISES:\s*(.*)', line)
        if match and squash(match.group(1).strip()) in report:
            return f"the report has what it should not: {match.group(1).strip()}"
    return None

def run_raises_tests():
    def one(bjo_file):
        res = subprocess.run(["dotnet", str(COMPILER_DLL), "--raises", str(bjo_file)],
                             capture_output=True, text=True)
        return bjo_file, judge_raises_test(bjo_file, res.returncode, res.stdout + res.stderr)

    total, failed, failures = 0, 0, []
    with ThreadPoolExecutor(max_workers=MAX_JOBS) as executor:
        for bjo_file, reason in executor.map(one, raises_files):
            total += 1
            if reason:
                failed += 1
                failures.append(f"{bjo_file.name}: {reason}")
    return "raises", total, failed, failures

# --- Phase Runners ---
def run_repl_tests():
    REPL_DIR = Path("TestFiles/repl")
    r_total, r_failed = 0, 0
    r_failures = []
    
    files = list(REPL_DIR.glob("*.in")) if REPL_DIR.exists() else []

    # Sessionerna delar ingenting, och var och en är mest en kall
    # kompilatorstart, så de körs samtidigt i stället för i följd.
    def run_session(in_file):
        with open(in_file) as stdin:
            return subprocess.run(["dotnet", COMPILER_DLL, "--repl"], stdin=stdin,
                                  stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)

    with ThreadPoolExecutor(max_workers=max(1, min(MAX_JOBS, len(files)))) as pool:
        sessions = list(pool.map(run_session, files))

    if files:
        for in_file, res in zip(files, sessions):
            repl_name = in_file.stem
            r_total += 1
            expected = in_file.with_suffix(".expected")

            # Clean output
            cleaned_lines = []
            for line in res.stdout.splitlines():
                line = re.sub(r'^(bjo> |\.\.\.> )*', '', line)
                # Sessions run at the same time, so one may wait for
                # another's build of a shared import.
                if not re.match(r'^(Building imported module|Waiting for another build of|$)', line):
                    cleaned_lines.append(line)
            out_text = "\n".join(cleaned_lines) + ("\n" if cleaned_lines else "")
            
            if not expected.exists():
                r_failed += 1
                r_failures.append(f"{repl_name}: no recorded transcript")
            else:
                expected_text = expected.read_text()
                if out_text != expected_text:
                    r_failed += 1
                    r_failures.append(f"{repl_name}: the session no longer matches its transcript")
                    diff_file = LOG_DIR / f"repl_{repl_name}.diff"
                    with open(diff_file, "w") as df:
                        df.write("EXPECTED:\n" + expected_text + "\nGOT:\n" + out_text)
                    
    return "repl", r_total, r_failed, r_failures

def run_unit_solver_tests():
    UNITS_DIR = Path("TestFiles/units")
    u_total, u_failed = 0, 0
    u_failures = []

    for script in sorted(UNITS_DIR.glob("*.units")) if UNITS_DIR.exists() else []:
        u_total += 1
        res = subprocess.run(["dotnet", COMPILER_DLL, "--solve-units", str(script)],
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        expected = script.with_suffix(".expected")
        if not expected.exists():
            u_failed += 1
            u_failures.append(f"{script.stem}: no recorded transcript")
        elif res.stdout != expected.read_text():
            u_failed += 1
            u_failures.append(f"{script.stem}: the solver no longer matches its transcript")
            with open(LOG_DIR / f"units_{script.stem}.diff", "w") as df:
                df.write("EXPECTED:\n" + expected.read_text() + "\nGOT:\n" + res.stdout)

    return "units", u_total, u_failed, u_failures

def run_reproducibility():
    # Single compiles, on purpose: what is measured is that the same source
    # gives the same bytes when compiled alone. A batch is compared with a
    # compile alone by run_batch_matches_alone.
    # Copies, because the numbered tests build and delete the originals at the
    # same time.
    repro_dir = LOG_DIR / "repro"
    repro_dir.mkdir(exist_ok=True)
    for name in ("006_modules_and_input.bjo", "006_lib.bjo"):
        if Path("TestFiles", name).exists():
            shutil.copy(Path("TestFiles", name), repro_dir / name)
    REPRO_MAIN = repro_dir / "006_modules_and_input.bjo"
    REPRO_DEP = repro_dir / "006_lib"
    rp_failed = 0
    rp_failures = []
    
    if not REPRO_MAIN.exists():
        return "repro", 0, 0, []
        
    def repro_build(env_var, val):
        for ext in (".dll", ".bjoi", ".pdb"):
            REPRO_DEP.with_suffix(ext).unlink(missing_ok=True)
        for ext in (".exe", ".dll", ".bjoi", ".runtimeconfig.json", ".deps.json", ".pdb"):
            REPRO_MAIN.with_suffix(ext).unlink(missing_ok=True)
            
        env = os.environ.copy()
        env[env_var] = val
        res = subprocess.run(["dotnet", COMPILER_DLL, str(REPRO_MAIN)], env=env, capture_output=True, text=True)
        if res.returncode != 0:
            return None
            
        md5s = []
        for f in (REPRO_DEP.with_suffix(".dll"), REPRO_MAIN.with_suffix(".exe")):
            if f.exists():
                with open(f, "rb") as file:
                    md5s.append(hashlib.md5(file.read()).hexdigest())
            else:
                md5s.append("MISSING")
        return " ".join(md5s)

    repro_a = repro_build("BJOLANG_X", "1")
    repro_b = repro_build("BJOLANG_X", "1")
    repro_c = repro_build("BJOLANG_OUT_OF_PROCESS_DEPS", "1")
    
    if repro_a and repro_b and repro_c:
        if repro_a != repro_b:
            rp_failed = 1
            rp_failures.append(f"two identical builds differed: {repro_a} vs {repro_b}")
        if repro_a != repro_c:
            rp_failed = 1
            rp_failures.append(f"in-process {repro_a} vs out-of-process {repro_c} — compilation state has leaked")
    else:
        rp_failed = 1
        rp_failures.append("a reproducibility build did not compile")
        
    for ext in (".dll", ".bjoi", ".pdb"):
        REPRO_DEP.with_suffix(ext).unlink(missing_ok=True)
    for ext in (".exe", ".dll", ".bjoi", ".runtimeconfig.json", ".deps.json", ".pdb"):
        REPRO_MAIN.with_suffix(ext).unlink(missing_ok=True)
        
    return "repro", 0, rp_failed, rp_failures

def run_batch_matches_alone():
    # A batch keeps what it read and checked of the imports for the next file
    # (Pipeline.cacheLoadedModules, Inference.checkModulesKept). Each file must
    # still compile to exactly what it compiles to alone. A file that differs
    # has taken something from a file before it in the batch: run it with
    # BJOLANG_BATCH_NO_CACHE=1 to see whether the caches are the cause.
    # - A sample of the numbered tests that import no file of their own, so
    #   that each compiles from a copy. In a fixed shuffled order, so that a
    #   failure reproduces.
    # - Copies, because the numbered tests build and delete the originals at
    #   the same time.
    work = LOG_DIR / "batch-alone"
    shutil.rmtree(work, ignore_errors=True)
    work.mkdir()

    def standalone(path):
        text = Path(path).read_text()
        return '(import "' not in text and '(include "' not in text and '"../' not in text

    eligible = [f for f in bjo_files if standalone(f)]
    step = max(1, len(eligible) // 36)
    sample = eligible[::step]
    random.Random(7).shuffle(sample)
    copies = []
    for f in sample:
        shutil.copy(f, work / Path(f).name)
        copies.append(work / Path(f).name)

    def emitted(path):
        return built_hashes(path)

    def clean(path):
        for ext in (".exe", ".dll", ".bjoi", ".pdb", ".runtimeconfig.json", ".deps.json", ".bjobuild"):
            path.with_suffix(ext).unlink(missing_ok=True)

    # The batch first, as the test suite's own batches compile.
    report = work / "batch.report"
    COMPILER_SLOTS.acquire(1)
    try:
        subprocess.run(["dotnet", str(COMPILER_DLL), "--batch", "--report", str(report)]
                       + [str(c) for c in copies], capture_output=True, text=True)
    finally:
        COMPILER_SLOTS.release()

    batch_status = {}
    if report.exists():
        for line in report.read_text().splitlines():
            if line.strip():
                entry = json.loads(line)
                batch_status[Path(entry["file"]).name] = entry["status"]
    in_batch = {c.name: emitted(c) for c in copies}
    for c in copies:
        clean(c)

    def alone(path):
        COMPILER_SLOTS.acquire(1)
        try:
            res = subprocess.run(["dotnet", str(COMPILER_DLL), str(path)],
                                 capture_output=True, text=True)
        finally:
            COMPILER_SLOTS.release()
        return path.name, res.returncode, emitted(path)

    with ThreadPoolExecutor(max_workers=8) as pool:
        alone_results = list(pool.map(alone, copies))

    b_total, b_failed = 0, 0
    b_failures = []
    for name, status, cs in alone_results:
        b_total += 1
        if batch_status.get(name) != status:
            b_failed += 1
            b_failures.append(f"{name}: exit {batch_status.get(name)} in the batch, {status} alone")
        elif in_batch[name] != cs:
            b_failed += 1
            b_failures.append(f"{name}: the batch's assemblies differ from what it compiles to alone")

    return "batchsame", b_total, b_failed, b_failures

def run_server_matches_alone():
    # A compile server (Serve.fs) runs many compiles in one process and keeps
    # the checked imports between them, as a batch does. Each compile must
    # still give what it gives in a process of its own: the same exit code,
    # the same stdout and stderr, and the same assemblies and PDB.
    # - The files compile one after another in one server, so that what one
    #   leaves behind reaches the next. A library and the program that
    #   imports it are among them, and so are error tests.
    # - BJOLANG_SERVE=wait makes every compile go to the server.
    #   BJOLANG_TEST_SERVER gives the test a server of its own, and
    #   BJOLANG_SERVE_IDLE ends it soon after.
    work = LOG_DIR / "server-alone"
    shutil.rmtree(work, ignore_errors=True)
    work.mkdir()

    def standalone(path):
        text = Path(path).read_text()
        return '(import "' not in text and '(include "' not in text and '"../' not in text

    eligible = [f for f in bjo_files if standalone(f)]
    step = max(1, len(eligible) // 12)
    sample = eligible[::step][:12] + [f for f in all_error_files if standalone(f)][::97][:6]
    random.Random(11).shuffle(sample)
    for name in ("006_lib.bjo", "006_modules_and_input.bjo"):
        if Path("TestFiles", name).exists():
            sample.append(Path("TestFiles", name))
    copies = []
    for f in sample:
        shutil.copy(f, work / Path(f).name)
        copies.append(work / Path(f).name)

    outputs = (".exe", ".dll", ".bjoi", ".pdb", ".runtimeconfig.json", ".deps.json", ".bjobuild")

    def clean():
        for c in copies:
            for ext in outputs:
                c.with_suffix(ext).unlink(missing_ok=True)

    def compile_one(env, c):
        COMPILER_SLOTS.acquire(1)
        try:
            res = subprocess.run(["dotnet", str(COMPILER_DLL), str(c)],
                                 env=env, capture_output=True, text=True)
        finally:
            COMPILER_SLOTS.release()
        return (res.returncode, res.stdout, res.stderr, built_hashes(c))

    def compile_all(env):
        results = {}
        for c in copies:
            results[c.name] = compile_one(env, c)
        # The program twice more, each time with its library's and its own
        # outputs gone, so that the library is built with it. The first of
        # these reads the program's imports and the server caches them; the
        # second takes them from the cache. Reading a source's imports once
        # made names, so the second compile named things differently.
        again = [c for c in copies if c.name.startswith("006_")]
        if len(again) == 2:
            main = work / "006_modules_and_input.bjo"
            for round in (1, 2):
                for c in again:
                    for ext in outputs:
                        c.with_suffix(ext).unlink(missing_ok=True)
                results[f"{main.name} (again, {round})"] = compile_one(env, main)
        return results

    clean()
    alone = compile_all(dict(os.environ, BJOLANG_SERVE="0"))
    clean()
    served = compile_all(dict(os.environ, BJOLANG_SERVE="wait", BJOLANG_SERVE_IDLE="5",
                              BJOLANG_TEST_SERVER=str(os.getpid())))
    clean()

    s_total, s_failed = 0, 0
    s_failures = []
    for key in alone:
        s_total += 1
        a, b = alone[key], served.get(key, (None, "", "", {}))
        what = [label for label, x, y in (("exit code", a[0], b[0]), ("stdout", a[1], b[1]),
                                          ("stderr", a[2], b[2]), ("output files", a[3], b[3])) if x != y]
        if what:
            s_failed += 1
            s_failures.append(f"{key}: the server's {', '.join(what)} differ from a compile alone")

    # A library whose recorded dependency is removed between two compiles in
    # one server. The server keeps what it read of the library, and must
    # still resolve the dependency again and report it as missing.
    gone = work / "gone"

    def gone_case(env):
        shutil.rmtree(gone, ignore_errors=True)
        (gone / "src").mkdir(parents=True)
        (gone / "src" / "leaf.bjo").write_text('(import (std prelude))\n(export leaf)\n(: leaf (-> int))\n(defun (leaf) 7)\n')
        (gone / "src" / "mid.bjo").write_text('(import (std prelude))\n(import (gone leaf))\n(export mid)\n(: mid (-> int))\n(defun (mid) (leaf))\n')
        (gone / "app.bjo").write_text('(import (std prelude))\n(import (gone mid))\n(defun (main) (println (int->string (mid))) 0)\n')
        (gone / "roots.bjo").write_text('(roots (root (gone) "src"))\n')
        cmd = ["dotnet", str(COMPILER_DLL), "--roots", str(gone / "roots.bjo"), str(gone / "app.bjo")]
        COMPILER_SLOTS.acquire(1)
        try:
            first = subprocess.run(cmd, env=env, capture_output=True, text=True)
            for leftover in ("src/leaf.bjo", "src/leaf.dll", "src/mid.bjo", "app.exe", "app.bjobuild"):
                (gone / leftover).unlink(missing_ok=True)
            second = subprocess.run(cmd, env=env, capture_output=True, text=True)
        finally:
            COMPILER_SLOTS.release()
        return first.returncode, second.returncode, second.stdout, second.stderr

    alone_gone = gone_case(dict(os.environ, BJOLANG_SERVE="0"))
    served_gone = gone_case(dict(os.environ, BJOLANG_SERVE="wait", BJOLANG_SERVE_IDLE="5",
                                 BJOLANG_TEST_SERVER=str(os.getpid())))
    s_total += 1
    if alone_gone != served_gone or "(gone leaf)" not in served_gone[2]:
        s_failed += 1
        s_failures.append("a dependency removed between two compiles: the server said "
                          f"{(served_gone[2] + served_gone[3])[-300:]!r}, a compile alone said "
                          f"{(alone_gone[2] + alone_gone[3])[-300:]!r}")
    shutil.rmtree(gone, ignore_errors=True)

    # Two projects built in turn in one server, one of them edited between.
    # Each graph build must report what it built as a build alone does: a
    # server that found a build stale only after it had written its modules
    # once refused it, and the client built again and found them current.
    turns = work / "turns"

    def turns_case(env):
        shutil.rmtree(turns, ignore_errors=True)
        for p in ("one", "two"):
            (turns / p).mkdir(parents=True)
            (turns / p / "a.bjo").write_text('(export a)\n(: a (-> int))\n(defun (a) 1)\n')
            (turns / p / "b.bjo").write_text('(import "a.bjo")\n(export b)\n(: b (-> int))\n(defun (b) (+ (a) 1))\n')

        def build(p):
            res = subprocess.run(["dotnet", str(COMPILER_DLL), "--build-graph", str(turns / p / "a.bjo"),
                                  str(turns / p / "b.bjo")], env=env, capture_output=True, text=True)
            return (p, res.returncode, sorted(line.replace(str(turns), "") for line in res.stdout.splitlines()
                                              if str(turns) in line))

        COMPILER_SLOTS.acquire(1)
        try:
            said = [build("one"), build("two"), build("one")]
            time.sleep(0.01)
            (turns / "one" / "a.bjo").write_text('(export a)\n(: a (-> int))\n(defun (a) 2)\n')
            said += [build("one"), build("two")]
        finally:
            COMPILER_SLOTS.release()
        return said

    alone_turns = turns_case(dict(os.environ, BJOLANG_SERVE="0"))
    served_turns = turns_case(dict(os.environ, BJOLANG_SERVE="wait", BJOLANG_SERVE_IDLE="5",
                                   BJOLANG_TEST_SERVER=str(os.getpid())))
    s_total += 1
    if alone_turns != served_turns:
        s_failed += 1
        s_failures.append(f"two projects in turn: the server said {served_turns!r}, builds alone said {alone_turns!r}")
    shutil.rmtree(turns, ignore_errors=True)

    # A library that another process replaces while the server compiles, after
    # the server has loaded it. The server must notice, and not compile the
    # next program against the one it holds.
    # - The test holds the lock of `c` (`with-module-lock` in src/driver.bjo),
    #   so the compile waits there, with `a` loaded for `b`.
    # - The modules are under BJOLANG_HOME: the server loads others anew for
    #   each compile.
    home = (work / "replaced").resolve()
    library = home / "lib" / "swap"
    library.mkdir(parents=True)
    for part in ("runtime", "lib/std"):
        (home / part).symlink_to(Path(os.environ["BJOLANG_HOME"]).resolve() / part)
    server = dict(os.environ, BJOLANG_HOME=str(home), BJOLANG_SERVE="wait", BJOLANG_SERVE_IDLE="5",
                  BJOLANG_TEST_SERVER=str(os.getpid()))

    def number(name, value):
        return f"(: {name} (-> int))\n(defun ({name}) {value})\n"

    def compiled(name, env):
        return subprocess.run(["dotnet", str(COMPILER_DLL), str(home / name)], env=env, capture_output=True, text=True)

    (library / "a.bjo").write_text("(export one two)\n" + number("one", 1) + number("two", 2))
    (home / "use.bjo").write_text('(import "lib/swap/a.bjo")\n(defun (main) (println (int->string (two))) 0)\n')
    (home / "app.bjo").write_text('(import "lib/swap/c.bjo")\n(defun (main) (println (int->string (c))) 0)\n')
    lock = Path(tempfile.gettempdir()) / "bjolang-locks" / (
        hashlib.sha256(str(library / "c.bjo").encode()).hexdigest()[:32].upper() + ".lock")
    COMPILER_SLOTS.acquire(1)
    try:
        first = compiled("use.bjo", dict(server, BJOLANG_SERVE="0"))
        shutil.move(library, home / "later")
        library.mkdir()
        (library / "a.bjo").write_text("(export one)\n" + number("one", 1))
        (library / "b.bjo").write_text('(import "a.bjo")\n(export b)\n' + number("b", "(one)"))
        (library / "c.bjo").write_text('(import "b.bjo")\n(export c)\n' + number("c", "(b)"))
        with ThreadPoolExecutor(max_workers=1) as pool, open(lock, "a") as held:
            fcntl.flock(held, fcntl.LOCK_EX)
            during = pool.submit(compiled, "app.bjo", server)
            limit = time.time() + 60
            while not (library / "b.dll").exists() and not during.done() and time.time() < limit:
                time.sleep(0.02)
            for f in (home / "later").iterdir():
                os.replace(f, library / f.name)
        (home / "use.exe").unlink(missing_ok=True)
        after = compiled("use.bjo", server)
    finally:
        COMPILER_SLOTS.release()
    s_total += 1
    if first.returncode != 0 or during.result().returncode != 0 or after.returncode != 0:
        s_failed += 1
        s_failures.append("a library replaced during a compile: " + " | ".join(
            f"exit {r.returncode}: {(r.stdout + r.stderr)[-300:]!r}" for r in (first, during.result(), after)))
    shutil.rmtree(home, ignore_errors=True)

    return "serversame", s_total, s_failed, s_failures

def run_staleness():
    STALE_DIR = LOG_DIR / "staleness"
    s_total, s_failed = 0, 0
    s_failures = []
    
    STALE_DIR.mkdir(exist_ok=True)
    
    (STALE_DIR / "leaf.bjo").write_text("(export flavour)\n(import (std prelude))\n(: flavour (-> string))\n(defun (flavour) \"banana\")\n")
    (STALE_DIR / "middle.bjo").write_text("(export describe)\n(import (std prelude))\n(import \"leaf.bjo\")\n(: describe (-> string))\n(defun (describe) (string-append \"a \" (flavour)))\n")
    (STALE_DIR / "app.bjo").write_text("(import (std prelude))\n(import \"middle.bjo\")\n(defun (main args) (println (describe)) 0)\n")
    
    def stale_check(label, wanted, got):
        nonlocal s_total, s_failed, s_failures
        s_total += 1
        if got == wanted:
            pass # OK
        else:
            s_failed += 1
            s_failures.append(f"{label}: got '{got}', wanted '{wanted}'")

    res = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "app.bjo")], capture_output=True, text=True)
    if res.returncode == 0:
        app_res = subprocess.run(["dotnet", str(STALE_DIR / "app.exe")], capture_output=True, text=True)
        stale_check("a chain of three modules builds", "a banana\n", app_res.stdout)
        
        leaf = (STALE_DIR / "leaf.bjo")
        leaf.write_text(leaf.read_text().replace('"banana"', '"cloudberry"'))
        
        res2 = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "app.bjo")], capture_output=True, text=True)
        if res2.returncode == 0:
            app_res2 = subprocess.run(["dotnet", str(STALE_DIR / "app.exe")], capture_output=True, text=True)
            stale_check("an edit two modules down reaches the program", "a cloudberry\n", app_res2.stdout)
        else:
            stale_check("an edit two modules down reaches the program", "a cloudberry\n", "it did not compile")
            
        res3 = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "app.bjo")], capture_output=True, text=True)
        stale_check("a build with nothing changed rebuilds nothing", 0, res3.stdout.count("Building imported module"))

        # An import added to a program that was built before: the module it
        # names is built first, though the program's record does not have it.
        app = STALE_DIR / "app.bjo"
        (STALE_DIR / "added.bjo").write_text("(export extra)\n(import (std prelude))\n(: extra (-> string))\n(defun (extra) \"with cream\")\n")
        app.write_text(app.read_text().replace('(import "middle.bjo")', '(import "middle.bjo")\n(import "added.bjo")')
                       .replace("(println (describe))", '(println (string-append/3 (describe) " " (extra)))'))

        def build_app():
            built = subprocess.run(["dotnet", COMPILER_DLL, str(app)], capture_output=True, text=True)
            if built.returncode != 0:
                return "it did not compile: " + built.stdout[-300:]
            return subprocess.run(["dotnet", str(STALE_DIR / "app.exe")], capture_output=True, text=True).stdout

        stale_check("an added import of a module never built is built", "a cloudberry with cream\n", build_app())

        # The same when that module was built, and has changed since.
        (STALE_DIR / "sauce.bjo").write_text("(export sauce)\n(import (std prelude))\n(: sauce (-> string))\n(defun (sauce) \"jam\")\n")
        subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "sauce.bjo")], capture_output=True, text=True)
        (STALE_DIR / "sauce.bjo").write_text((STALE_DIR / "sauce.bjo").read_text().replace('"jam"', '"syrup"'))
        app.write_text(app.read_text().replace('(import "added.bjo")', '(import "added.bjo")\n(import "sauce.bjo")')
                       .replace("(extra)))", "(sauce)))"))
        stale_check("an added import of a module changed since it was built is rebuilt", "a cloudberry syrup\n", build_app())

        # A library without its interface file cannot be imported, so it is
        # out of date: the next build rebuilds it, and only it.
        (STALE_DIR / "leaf.bjoi").unlink()
        res4 = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "app.bjo")], capture_output=True, text=True)
        stale_check("a library whose interface file is gone is rebuilt", (0, 1, True),
                    (res4.returncode, res4.stdout.count("Building imported module"), (STALE_DIR / "leaf.bjoi").exists()))

        # A library of another interface format is out of date. Copying it gives
        # the `.dll` a new time, and the record is then not of that `.dll`.
        record = STALE_DIR / "leaf.bjobuild"
        lines = record.read_text().split("\n")
        stale_check("a build record names its interface format", 1,
                    sum(l.startswith("interface-format ") for l in lines))
        record.write_text("\n".join("interface-format 1.1" if l.startswith("interface-format ") else l for l in lines))
        os.utime(STALE_DIR / "leaf.dll")
        res5 = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "app.bjo")], capture_output=True, text=True)
        stale_check("a copied library of an older format is rebuilt", (0, 1, False),
                    (res5.returncode, res5.stdout.count("Building imported module"), "interface-format 1.1" in record.read_text()))
    else:
        stale_check("a chain of three modules builds", "a banana\n", "it did not compile")

    # An import written in an included file is a dependency of the module that
    # includes it, so an edit to what it imports reaches the program.
    (STALE_DIR / "incdep.bjo").write_text("(export dep-f)\n(import (std prelude))\n(: dep-f (-> int int))\n(defun (dep-f x) (+ x 1))\n")
    (STALE_DIR / "incpart.bjo").write_text("(import \"incdep.bjo\")\n(: g (-> int int))\n(defun (g x) (dep-f x))\n")
    (STALE_DIR / "inclib.bjo").write_text("(export g)\n(import (std prelude))\n(include \"incpart.bjo\")\n")
    (STALE_DIR / "incapp.bjo").write_text("(import (std prelude))\n(import \"inclib.bjo\")\n(defun (main args) (println (->str (g 1))) 0)\n")

    res = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "incapp.bjo")], capture_output=True, text=True)
    if res.returncode == 0:
        app_res = subprocess.run(["dotnet", str(STALE_DIR / "incapp.exe")], capture_output=True, text=True)
        stale_check("an import in an included file builds", "2\n", app_res.stdout)

        dep = (STALE_DIR / "incdep.bjo")
        dep.write_text(dep.read_text().replace("(+ x 1)", "(+ x 100)"))

        res2 = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "incapp.bjo")], capture_output=True, text=True)
        if res2.returncode == 0:
            app_res2 = subprocess.run(["dotnet", str(STALE_DIR / "incapp.exe")], capture_output=True, text=True)
            stale_check("an edit to what an included file imports reaches the program", "101\n", app_res2.stdout)
        else:
            stale_check("an edit to what an included file imports reaches the program", "101\n", "it did not compile")

        # The library's build record keeps what its source imports, and while
        # no file of it is newer the check reads that instead of the source.
        record = (STALE_DIR / "inclib.bjobuild").read_text()
        stale_check("a build record keeps the imports of an included file", True,
                    'fact-import (import "incdep.bjo")' in record or record)

        def edit_dep_and_run(old, new):
            dep.write_text(dep.read_text().replace(old, new))
            built = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "incapp.bjo")], capture_output=True, text=True)
            if built.returncode != 0:
                return "it did not compile"
            return subprocess.run(["dotnet", str(STALE_DIR / "incapp.exe")], capture_output=True, text=True).stdout

        stale_check("an edit reaches the program through the recorded imports", "1001\n",
                    edit_dep_and_run("(+ x 100)", "(+ x 1000)"))

        # A record written before records kept them: the source is read.
        lines = (STALE_DIR / "inclib.bjobuild").read_text().split("\n")
        (STALE_DIR / "inclib.bjobuild").write_text(
            "\n".join(l for l in lines if l != "facts" and not l.startswith("fact-")))
        stale_check("an edit reaches the program past a record without them", "10001\n",
                    edit_dep_and_run("(+ x 1000)", "(+ x 10000)"))
    else:
        stale_check("an import in an included file builds", "2\n", "it did not compile")

    # The file of an (include-bytes ...) is a source of the module that
    # reads it, so a change to the data rebuilds that module.
    (STALE_DIR / "data.bin").write_bytes(bytes([7]))
    (STALE_DIR / "binlib.bjo").write_text("(export data)\n(import (std prelude))\n(: (RoSpan byte))\n(def data (include-bytes \"data.bin\"))\n")
    (STALE_DIR / "binapp.bjo").write_text("(import (std prelude))\n(import \"binlib.bjo\")\n(defun (main args) (println (->str (cast int (ro-span-ref data 0)))) 0)\n")

    def build_binapp():
        built = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "binapp.bjo")], capture_output=True, text=True)
        if built.returncode != 0:
            return "it did not compile"
        return subprocess.run(["dotnet", str(STALE_DIR / "binapp.exe")], capture_output=True, text=True).stdout

    stale_check("a module of include-bytes builds", "7\n", build_binapp())
    (STALE_DIR / "data.bin").write_bytes(bytes([42]))
    stale_check("a change to an include-bytes file reaches the program", "42\n", build_binapp())

    # A module edited while a REPL session uses it: the session reloads, so
    # an earlier entry's function calls the new code, and a name the edit
    # added to the export list is bound.
    reload_mod = (STALE_DIR / "reloaded.bjo").resolve()
    reload_mod.write_text("(export val)\n(: val (-> int int))\n(defun (val x) (+ x 1))\n")
    session = subprocess.Popen(["dotnet", COMPILER_DLL, "--repl"], stdin=subprocess.PIPE,
                               stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)

    def repl_until(marker):
        seen = []
        for line in session.stdout:
            seen.append(line)
            if marker in line:
                break
        return "".join(seen)

    session.stdin.write(f'(import "{reload_mod}")\n(: g (-> int int))\n(defun (g x) (* 2 (val x)))\n(g 1)\n"sync-one"\n')
    session.stdin.flush()
    before = repl_until("sync-one")
    stale_check("a REPL session runs an imported module", True, "4\n" in before or before)

    reload_mod.write_text("(export val val2)\n(: val (-> int int))\n(defun (val x) (+ x 100))\n(: val2 (-> int int))\n(defun (val2 x) x)\n")
    session.stdin.write("(g 1)\n(val2 7)\n")
    session.stdin.close()
    after = session.stdout.read()
    session.wait()
    stale_check("a module edited during a REPL session is reloaded", True,
                "changed: reloading the session" in after and "202\n" in after and "7\n" in after
                or after)

    # Several stale imports are built in worker processes, at the same time
    # (see `Pipeline.buildImportsFirst`); a single one is built in the
    # compiler's own process. The timing report names the in-process builds.
    for name, value in (("pa", 1), ("pb", 2), ("pc", 3)):
        (STALE_DIR / f"{name}.bjo").write_text(
            f"(export {name})\n(import (std prelude))\n(: {name} (-> int))\n(defun ({name}) {value})\n")
    (STALE_DIR / "psum.bjo").write_text(
        "(export psum)\n(import (std prelude))\n(import \"pa.bjo\")\n(import \"pb.bjo\")\n(import \"pc.bjo\")\n"
        "(: psum (-> int))\n(defun (psum) (+ (pa) (+ (pb) (pc))))\n")
    (STALE_DIR / "papp.bjo").write_text(
        "(import (std prelude))\n(import \"psum.bjo\")\n(defun (main args) (println (->str (psum))) 0)\n")

    def build_papp(extra_env=None):
        env = dict(os.environ, BJOLANG_TIMING="1", **(extra_env or {}))
        built = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "papp.bjo")],
                               capture_output=True, text=True, env=env)
        ran = ""
        if built.returncode == 0:
            ran = subprocess.run(["dotnet", str(STALE_DIR / "papp.exe")], capture_output=True, text=True).stdout
        return built, ran

    def set_values(values):
        for name, value in values.items():
            f = STALE_DIR / f"{name}.bjo"
            f.write_text(re.sub(r"\(defun \((\w+)\) -?\d+\)", rf"(defun (\1) {value})", f.read_text()))

    built, ran = build_papp()
    stale_check("a module of four stale imports builds", "6\n", ran or built.stdout)

    set_values({"pa": 10, "pb": 20, "pc": 30})
    built, ran = build_papp()
    stale_check("several stale imports are built in worker processes", ("60\n", 3, False),
                (ran or built.stdout, built.stdout.count("Building imported module"),
                 "dependency build (in process)" in built.stderr))

    set_values({"pa": 100})
    built, ran = build_papp()
    stale_check("a single stale import is built", "150\n", ran or built.stdout)

    set_values({"pb": 200, "pc": 300})
    built, ran = build_papp()
    stale_check("two of the stale imports are built", "600\n", ran or built.stdout)

    # One of several stale imports does not compile. The workers say nothing
    # about it, and the compiler's own build of it reports the error.
    set_values({"pa": 1000})
    pc = STALE_DIR / "pc.bjo"
    pc.write_text(pc.read_text().replace("(defun (pc) 300)", "(defun (pc) \"three\")"))
    built, _ = build_papp()
    stale_check("an error in one of several stale imports names its file", (True, True),
                (built.returncode != 0, "pc.bjo:" in built.stdout or built.stdout))

    # Removing a `:specialise` entry changes the library's `.bjoi`, so an
    # intermediate caller library must be rebuilt rather than left calling a
    # deleted pre-specialised method.
    spec_lib = STALE_DIR / "spec_lib.bjo"
    spec_caller = STALE_DIR / "spec_caller.bjo"
    spec_app = STALE_DIR / "spec_app.bjo"
    spec_lib_with = (
        "(export sum-up)\n(import (std prelude))\n"
        "(: (-> %c int) (where (Iterable %c #:elem int)))\n"
        "(defun (sum-up xs) (loop (:for x xs) (:acc n (summing x)) => n))\n"
        "(:specialise sum-up ((%c (Vec int))))\n"
    )
    spec_lib_without = (
        "(export sum-up)\n(import (std prelude))\n"
        "(: (-> %c int) (where (Iterable %c #:elem int)))\n"
        "(defun (sum-up xs) (loop (:for x xs) (:acc n (summing x)) => n))\n"
    )
    spec_lib.write_text(spec_lib_with)
    spec_caller.write_text(
        "(export run-sum)\n(import (std prelude))\n(import \"spec_lib.bjo\")\n"
        "(: (-> int))\n(defun (run-sum) (sum-up (list->vec (list 1 2 3))))\n"
    )
    spec_app.write_text(
        "(import (std prelude))\n(import \"spec_caller.bjo\")\n"
        "(defun (main) (println (int->string (run-sum))))\n"
    )
    b1 = subprocess.run(["dotnet", COMPILER_DLL, str(spec_app)], capture_output=True, text=True)
    r1 = subprocess.run(["dotnet", str(STALE_DIR / "spec_app.exe")], capture_output=True, text=True) if b1.returncode == 0 else None
    stale_check("caller using :specialise builds and runs", "6\n", r1.stdout if r1 else b1.stdout)

    spec_lib.write_text(spec_lib_without)
    b2 = subprocess.run(["dotnet", COMPILER_DLL, str(spec_app)], capture_output=True, text=True)
    r2 = subprocess.run(["dotnet", str(STALE_DIR / "spec_app.exe")], capture_output=True, text=True) if b2.returncode == 0 else None
    stale_check("removing :specialise rebuilds caller cleanly", (0, "6\n"),
                (r2.returncode if r2 else -1, r2.stdout if r2 else b2.stdout + b2.stderr))

    # Monomorphization pit (`--mono-pit`): two modules sharing a package-local
    # type route their instantiations of `list-sort` and `list-contains?` into
    # one shared `__mono.dll`, and editing a module body without changing its
    # demands leaves `__mono.dll` untouched.
    pit_dir = STALE_DIR / "mono_pit"
    pit_dir.mkdir(parents=True, exist_ok=True)
    pit_dll = pit_dir / ".bjo" / "__mono.dll"
    (pit_dir / "types.bjo").write_text(
        "(export Item)\n(import (std prelude))\n"
        "(type (: Item (Record (: id int) (: label string))))\n"
        "(impl (Ord Item) (defun (compare a b) (compare (record-ref a id) (record-ref b id))))\n"
    )
    (pit_dir / "mod_a.bjo").write_text(
        "(export sort-a has-a?)\n(import (std prelude))\n(import \"types.bjo\")\n"
        "(: (-> (List Item) (List Item)))\n(defun (sort-a xs) (list-sort xs))\n"
        "(: (-> (List Item) Item bool))\n(defun (has-a? xs x) (list-contains? xs x))\n"
    )
    (pit_dir / "mod_b.bjo").write_text(
        "(export sort-b has-b?)\n(import (std prelude))\n(import \"types.bjo\")\n"
        "(: (-> (List Item) (List Item)))\n(defun (sort-b xs) (list-sort xs))\n"
        "(: (-> (List Item) Item bool))\n(defun (has-b? xs x) (list-contains? xs x))\n"
    )
    (pit_dir / "main.bjo").write_text(
        "(import (std prelude))\n(import \"types.bjo\")\n(import \"mod_a.bjo\")\n(import \"mod_b.bjo\")\n"
        "(defun (main)\n"
        "  (def a (Item (id 2) (label \"b\")))\n"
        "  (def b (Item (id 1) (label \"a\")))\n"
        "  (def xs (list a b))\n"
        "  (println (str (int->string (record-ref (list-head (sort-a xs)) id)) \",\"\n"
        "                (int->string (record-ref (list-head (sort-b xs)) id)) \",\"\n"
        "                (displayed (has-a? xs b)) \",\" (displayed (has-b? xs a)))))\n"
    )
    pit_g = subprocess.run(
        ["dotnet", COMPILER_DLL, "--build-graph", "--deps-only", "--mono-pit", str(pit_dll), str(pit_dir / "main.bjo")],
        capture_output=True, text=True,
    )
    pit_m = subprocess.run(
        ["dotnet", COMPILER_DLL, "--mono-pit", str(pit_dll), str(pit_dir / "main.bjo")],
        capture_output=True, text=True,
    ) if pit_g.returncode == 0 else None
    pit_r = subprocess.run(["dotnet", str(pit_dir / "main.exe")], capture_output=True, text=True) if (pit_m and pit_m.returncode == 0) else None
    stale_check("mono pit builds shared __mono.dll and runs", (True, 0, "1,1,#t,#t\n"),
                (pit_dll.exists(), pit_r.returncode if pit_r else -1,
                 pit_r.stdout if pit_r else (pit_g.stdout + pit_g.stderr + (pit_m.stdout + pit_m.stderr if pit_m else ""))))
    if pit_dll.exists():
        pit_mtime_before = pit_dll.stat().st_mtime_ns
        # Body-only edit in mod_a with identical demands must not rebuild __mono.dll.
        (pit_dir / "mod_a.bjo").write_text(
            "(export sort-a has-a?)\n(import (std prelude))\n(import \"types.bjo\")\n"
            "(: (-> (List Item) (List Item)))\n(defun (sort-a xs) (def ys xs) (list-sort ys))\n"
            "(: (-> (List Item) Item bool))\n(defun (has-a? xs x) (list-contains? xs x))\n"
        )
        pit_g2 = subprocess.run(
            ["dotnet", COMPILER_DLL, "--build-graph", "--deps-only", "--mono-pit", str(pit_dll), str(pit_dir / "main.bjo")],
            capture_output=True, text=True,
        )
        stale_check("mono pit skips rebuild when demands are unchanged", (0, pit_mtime_before),
                    (pit_g2.returncode, pit_dll.stat().st_mtime_ns))

    return "staleness", s_total, s_failed, s_failures

def run_check_tests():
    # `--check` kör frontenden och stannar. Det som mäts är de två sakerna som
    # skiljer den från ett bygge: att den inte lämnar någon artefakt efter sig,
    # och att den säger exakt samma sak om ett trasigt program som ett bygge
    # gör — en check som rapporterar annorlunda vore en andra sanning om
    # programmet.
    # Copies, because the numbered tests and the error tests build and delete
    # the originals at the same time.
    check_dir = LOG_DIR / "check"
    check_dir.mkdir(exist_ok=True)
    for source in (Path("TestFiles/000_simple.bjo"), Path("TestFiles/errors/multi_type_errors.bjo")):
        if source.exists():
            shutil.copy(source, check_dir / source.name)
    GOOD = check_dir / "000_simple.bjo"
    BAD = check_dir / "multi_type_errors.bjo"
    c_total, c_failed = 0, 0
    c_failures = []

    def check_that(label, condition, detail=""):
        nonlocal c_total, c_failed
        c_total += 1
        if not condition:
            c_failed += 1
            c_failures.append(f"{label}{': ' + detail if detail else ''}")

    if GOOD.exists():
        for ext in (".exe", ".dll", ".runtimeconfig.json", ".deps.json", ".pdb"):
            GOOD.with_suffix(ext).unlink(missing_ok=True)

        res = subprocess.run(["dotnet", COMPILER_DLL, "--check", str(GOOD)], capture_output=True, text=True)
        check_that("a good file checks clean", res.returncode == 0, f"exit {res.returncode}")

        produced = [ext for ext in (".exe", ".dll") if GOOD.with_suffix(ext).exists()]
        check_that("a check writes no assembly", not produced, ", ".join(produced))

        for ext in (".exe", ".dll", ".runtimeconfig.json", ".deps.json", ".pdb"):
            GOOD.with_suffix(ext).unlink(missing_ok=True)

    if BAD.exists():
        checked = subprocess.run(["dotnet", COMPILER_DLL, "--check", str(BAD)], capture_output=True, text=True)
        built = subprocess.run(["dotnet", COMPILER_DLL, str(BAD)], capture_output=True, text=True)
        remove_artifacts(BAD)

        check_that("a bad file is rejected by --check", checked.returncode != 0)

        # Varje rad som är ett felmeddelande, i den ordning de kom. Banderoller
        # och "Compilation failed." hör till bygget, inte till diagnostiken.
        def diagnostics(output):
            return [
                line for line in output.splitlines()
                if line.strip() and not line.startswith("===") and not line.startswith("Compiling")
                and not line.startswith("Building imported module") and line != "Compilation failed."
                and not re.match(r'^\d+ errors?\.$', line)
            ]

        check_that(
            "--check says what a build says",
            diagnostics(checked.stdout) == diagnostics(built.stdout),
            "the two reports differ",
        )

    return "check", c_total, c_failed, c_failures

def run_read_conformance():
    """(std read) against the compiler's reader, over the source tree. See
    tools/read_conformance.py."""
    res = subprocess.run([sys.executable, "tools/read_conformance.py"],
                         stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    lines = res.stdout.splitlines()
    summary = [l for l in lines if l.endswith("files read the same.")]
    if not summary:
        return "read", 1, 1, ["tools/read_conformance.py did not finish:"] + lines[-20:]
    same, total = (int(w) for w in summary[-1].split()[0:3:2])
    failures = [l.strip() for l in lines if l.startswith("DIFFERS: ")]
    return "read", total, total - same, failures

def float_sum_failures(listing):
    # What is wrong with the machine code .NET printed (`DOTNET_JitDisasm`), one
    # line for each loop: an addition of doubles with an operand on the stack.
    # Only a method's last listing by the optimizing tier counts.
    last = {}
    for text in listing.split("; Assembly listing for method ")[1:]:
        title = text.split("\n", 1)[0]
        name = re.search(r":(sumsub\w+)[(\[]", title)
        if name and "(Tier1)" in title:
            last[name.group(1)] = text
    failures = []
    for name, text in sorted(last.items()):
        if re.search(r"\bv?addsd\b.*\[r[bs]p", text):
            calls = {c.split("(")[0] for c in re.findall(r"\bcall\s+(\S.*)", text)}
            failures.append(f"{name.replace('sub', '-')} keeps its sum in memory; its calls: {', '.join(sorted(calls))[:600]}")
    return len(last), failures


def vector_loop_failures(listing):
    # The `lanes-` functions whose machine code has no 256-bit addition or
    # comparison.
    last = {}
    for text in listing.split("; Assembly listing for method ")[1:]:
        title = text.split("\n", 1)[0]
        name = re.search(r":(lanessub\w+)[(\[]", title)
        if name and "(Tier1)" in title:
            last[name.group(1)] = text
    return len(last), [f"{name.replace('sub', '-')} is not made of vector instructions"
                       for name, text in sorted(last.items())
                       if not re.search(r"\bv(padd|pcmpgt|cmp\w*pd)\w*\b.*\bymm", text)]


def has_avx2():
    try:
        return "avx2" in Path("/proc/cpuinfo").read_text()
    except OSError:
        return False


def run_machine_code_tests():
    # That a loop keeps a sum of doubles in a register. A runtime or a .NET
    # that puts a call in the step of a walk makes such loops four times as
    # slow, and changes no answer. See `TestFiles/machine/float_sums.bjo`.
    SOURCE = Path("TestFiles/machine/float_sums.bjo")
    if os.name == "nt" or os.uname().machine != "x86_64" or not SOURCE.exists():
        return "machine", 0, 0, []
    wanted = SOURCE.read_text().count("(defun (sum-")
    lanes_wanted = SOURCE.read_text().count("(defun (lanes-") if has_avx2() else 0
    built = subprocess.run(["dotnet", COMPILER_DLL, str(SOURCE)], capture_output=True, text=True)
    if built.returncode != 0:
        return "machine", 1, 1, ["float_sums.bjo does not build: " + built.stdout[-500:]]
    listing = LOG_DIR / "float_sums.asm"
    # With tiers and profiles, as a program runs: the optimizer lays out and
    # inlines by the profile, and has made calls that it does not without one.
    env = {**os.environ, "DOTNET_TC_CallCountingDelayMs": "0", "DOTNET_JitDisasm": "sumsub* lanessub*",
           "DOTNET_JitStdOutFile": str(listing.resolve())}
    failures = []
    modes = ("dense", "joined", "short")
    for mode in modes:
        # On a busy machine .NET may not have optimized every function when the
        # program ends, so one that is missing gets more runs, with longer pauses
        # (milliseconds, eight of them).
        for wait in (100, 100, 500, 2000):
            listing.unlink(missing_ok=True)
            ran = subprocess.run(["dotnet", str(SOURCE.with_suffix(".exe")), mode, str(wait)], capture_output=True, text=True, env=env)
            if ran.returncode != 0 or not listing.exists():
                found = [f"float_sums.exe {mode} ended with {ran.returncode}: {ran.stderr[-500:]}"]
                break
            text = listing.read_text()
            seen, found = float_sum_failures(text)
            lanes_seen, lanes_found = vector_loop_failures(text) if lanes_wanted else (0, [])
            found = [f"{mode}: {f}" for f in found + lanes_found]
            if found or (seen, lanes_seen) == (wanted, lanes_wanted):
                break
            found = [f"{mode}: the machine code of {seen} sums and {lanes_seen} vector loops was printed, "
                     f"not of {wanted} and {lanes_wanted}"]
        failures += found
    remove_artifacts(SOURCE)
    return "machine", len(modes) * (wanted + lanes_wanted), len(failures), failures


def run_loop_step_tests():
    # That a loop changes its counter in place, once, and has one jump back:
    # what .NET needs to test the bounds of an array before the loop. No answer
    # depends on it. Read from the IL by `TestFiles/il/loop_steps.fsx`, since
    # the machine code differs between processors.
    SOURCE = Path("TestFiles/il/loop_steps.bjo")
    READER = Path("TestFiles/il/loop_steps.fsx")
    if not SOURCE.exists():
        return "steps", 0, 0, []
    wanted = {}
    for counters, name in re.findall(r"^;; counters: (\d+)\n\(: .*\)\n\(defun \((step-[^ )]+)", SOURCE.read_text(), re.M):
        wanted[name.replace("-", "sub")] = f"inplace={counters} moved=0 back=1"
    built = subprocess.run(["dotnet", COMPILER_DLL, str(SOURCE)], capture_output=True, text=True)
    if built.returncode != 0:
        return "steps", 1, 1, ["loop_steps.bjo does not build: " + built.stdout[-500:]]
    program = SOURCE.with_suffix(".exe")
    ran = subprocess.run(["dotnet", str(program)], capture_output=True, text=True)
    read = subprocess.run(["dotnet", "fsi", "--quiet", "--exec", str(READER), str(program)], capture_output=True, text=True)
    found = dict(line.split(" ", 1) for line in read.stdout.splitlines() if " " in line)
    failures = [f"{name.replace('sub', '-')}: {found.get(name, 'not found')}, not {counts}"
                for name, counts in wanted.items() if found.get(name) != counts]
    if len(wanted) != SOURCE.read_text().count("(defun (step-") or not wanted:
        failures.append("a step- function has no line that gives its counters")
    if ran.stdout != "(9 9 9 5 15 9 9 9 0 9)\n":
        failures.append("the loops give " + ran.stdout + ran.stderr[-300:])
    if read.returncode != 0:
        failures.append("the reader failed: " + (read.stdout + read.stderr)[-500:])
    remove_artifacts(SOURCE)
    return "steps", len(wanted) + 1, len(failures), failures


def run_signal_tests():
    # How a program ends when it is signalled, or fails while fibers still run.
    # `TestFiles/signals/exit.bjo` has a mode for each case. It writes "ready"
    # to standard error, which is not buffered, before it waits, and each
    # signal is sent after a "ready". See `BjolangRuntime/MainExit.cs`.
    SOURCE = Path("TestFiles/signals/exit.bjo")
    s_total, s_failed = 0, 0
    s_failures = []

    def check_that(label, condition, detail=""):
        nonlocal s_total, s_failed
        s_total += 1
        if not condition:
            s_failed += 1
            s_failures.append(f"{label}{': ' + str(detail) if detail else ''}")

    if os.name == "nt" or not SOURCE.exists():
        return "signals", s_total, s_failed, s_failures

    built = subprocess.run(["dotnet", COMPILER_DLL, str(SOURCE)], capture_output=True, text=True)
    if built.returncode != 0:
        check_that("the signal test program builds", False, built.stdout[-500:])
        return "signals", s_total, s_failed, s_failures

    # A short grace period, so that a case that waits for it is quick.
    env = {**os.environ, "BJO_EXIT_GRACE": "0.5"}

    def run(mode, signals):
        """Runs a mode, sends each signal after the next "ready", and returns
        (exit code, stdout, stderr, seconds from the first signal to the exit)."""
        proc = subprocess.Popen(["dotnet", str(SOURCE.with_suffix(".exe")), mode],
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, env=env)
        err_lines = []
        sent_at = None
        try:
            for sig in signals:
                # A signal after another one, given as a negative number, is
                # sent 0.1 s later rather than after a "ready".
                if sig < 0:
                    sig = -sig
                    time.sleep(0.1)
                else:
                    while True:
                        line = proc.stderr.readline()
                        if not line:
                            break
                        if line.strip() == "ready":
                            break
                        err_lines.append(line)
                if sent_at is None:
                    sent_at = time.time()
                proc.send_signal(sig)
            out, err = proc.communicate(timeout=30)
        except subprocess.TimeoutExpired:
            proc.kill()
            out, err = proc.communicate()
            return None, out, "".join(err_lines) + err, None
        ended = time.time()
        return proc.returncode, out, "".join(err_lines) + err, ended - (sent_at or ended)

    import signal as sig

    code, out, err, took = run("block", [sig.SIGTERM])
    check_that("SIGTERM keeps the output a block buffer held", out == "before\n", repr(out))
    check_that("and SIGTERM still ends the program", code == -sig.SIGTERM, code)

    code, out, err, took = run("block", [sig.SIGHUP])
    check_that("SIGHUP keeps the output a block buffer held", out == "before\n", repr(out))

    code, out, err, took = run("fail", [])
    check_that("main that raises while a fiber cannot stop exits with 1", code == 1, code)
    check_that("and says what main raised", "main raised" in err and "boom" in err, err[-400:])
    check_that("and how many fibers did not stop", "1 fiber did not stop" in err, err[-400:])
    check_that("and keeps the output", out == "before\n", repr(out))

    code, out, err, took = run("fiber-fails", [])
    check_that("a fiber that fails while another cannot stop exits with 1", code == 1, code)
    check_that("and says which failure", "a fiber that main started failed" in err and "the fiber failed" in err,
               err[-400:])

    code, out, err, took = run("slow-release", [])
    check_that("a release longer than the grace period runs to its end", out == "before\nreleased\n", repr(out))
    check_that("and the program exits with 0", code == 0, (code, err[-400:]))

    code, out, err, took = run("nap", [sig.SIGINT])
    check_that("Ctrl-C stops a fiber that can be cancelled, with 130", code == 130, code)
    check_that("at once, not after the grace period", took is not None and took < 0.45, took)
    check_that("and says nothing", err == "", err[-400:])

    code, out, err, took = run("stuck", [sig.SIGINT])
    check_that("Ctrl-C with a fiber that cannot stop exits after the grace period, with 130", code == 130, code)
    check_that("and says why", "interrupted (SIGINT)" in err and "1 fiber did not stop" in err, err[-400:])

    code, out, err, took = run("release", [sig.SIGINT])
    check_that("Ctrl-C runs the releases of main's scopes", out == "before\nreleased\n", repr(out))
    check_that("and exits with 130", code == 130, code)

    code, out, err, took = run("stuck", [sig.SIGINT, -sig.SIGINT])
    check_that("a second Ctrl-C ends the program at once", took is not None and took < 0.45, took)
    check_that("with 130", code in (130, -sig.SIGINT), code)
    check_that("and says what main's scope waited for", "still waiting for 1 fiber" in err, err[-400:])

    code, out, err, took = run("block", [sig.SIGINT])
    check_that("Ctrl-C while main blocks a thread names main", "main did not stop" in err, err[-400:])
    check_that("and keeps the output", out == "before\n", repr(out))

    code, out, err, took = run("handled", [sig.SIGINT, sig.SIGINT])
    check_that("a SIGINT the program handles is the program's",
               out == "before\nstopped by the signal\n", repr(out))
    check_that("and the one after it ends the program", code in (130, -sig.SIGINT), code)

    # The reader of standard output closes the pipe. .NET ignores SIGPIPE and
    # its console stream ignores EPIPE, so without the runtime's own stream
    # the program would write for ever. See `StandardOutputStream.cs`.
    proc = subprocess.Popen(["dotnet", str(SOURCE.with_suffix(".exe")), "endless"],
                            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=env)
    proc.stdout.readline()
    proc.stdout.close()
    try:
        code = proc.wait(timeout=30)
    except subprocess.TimeoutExpired:
        proc.kill()
        code = None
    check_that("a write to a pipe whose reader has gone ends the program with SIGPIPE",
               code == -sig.SIGPIPE, code)

    remove_artifacts(SOURCE)
    return "signals", s_total, s_failed, s_failures

def run_pdb_tests():
    # The locals a debugger shows of a build: the ones the program wrote,
    # under the names it wrote, and none of the compiler's; the PDB still the
    # one the assembly names. Read by `TestFiles/pdb/locals.fsx`.
    SOURCE = Path("TestFiles/pdb/locals.bjo")
    BJOROUTINE = Path("TestFiles/pdb/bjoroutine.bjo")
    READER = Path("TestFiles/pdb/locals.fsx")
    p_total, p_failed = 0, 0
    p_failures = []

    def check_that(label, condition, detail=""):
        nonlocal p_total, p_failed
        p_total += 1
        if not condition:
            p_failed += 1
            p_failures.append(f"{label}{': ' + str(detail) if detail else ''}")

    def build_and_read(source=SOURCE):
        built = subprocess.run(["dotnet", COMPILER_DLL, "-d", str(source)], capture_output=True, text=True)
        if built.returncode != 0:
            return None, built.stdout
        read = subprocess.run(["dotnet", "fsi", str(READER), str(source.with_suffix(".exe"))],
                              capture_output=True, text=True)
        facts = [line.split(" ", 1) for line in read.stdout.splitlines() if " " in line]
        return facts, read.stdout + read.stderr

    facts, output = build_and_read()
    if facts is None:
        check_that("the program builds", False, output)
    else:
        ran = subprocess.run(["dotnet", str(SOURCE.with_suffix(".exe"))], capture_output=True, text=True)
        check_that("the program runs", ran.stdout == "12\nbig 2\n[2 4 6]\n[30 20 10]\n[0 1 1 2 3]\n", ran.stdout + ran.stderr)

        # Where a debugger stops: inside the function the code is from. A brace
        # or a loop's scaffolding numbered as a continuation of the directive
        # above it lands past the function's end, often in the next one, where
        # a breakpoint then binds. A `defun` runs to the next blank line.
        lines = SOURCE.read_text().splitlines()
        defuns = {}
        for i, text in enumerate(lines):
            m = re.match(r"\(defun \(([^ )]+)", text)
            if m:
                end = i
                while end + 1 < len(lines) and lines[end + 1].strip():
                    end += 1
                defuns[m.group(1)] = (i + 1, end + 1)
        stops = [(method, int(n)) for k, v in facts if k == "line" for method, n in [v.split(" ")]]
        check_that("the debugger has lines to stop at", len(stops) > 10, stops)
        check_that("a function stops only at its own lines",
                   [(m, n) for m, n in stops
                    if m in defuns and not defuns[m][0] <= n <= defuns[m][1]] == [], stops)
        check_that("every stop is in some function",
                   [(m, n) for m, n in stops
                    if not any(a <= n <= b for a, b in defuns.values())] == [], stops)

        shown = [v for k, v in facts if k == "shown"]
        hidden = [v for k, v in facts if k == "hidden"]
        check_that("a name C# cannot spell is shown as written", "is-big?" in shown, shown)
        check_that("both of two bindings of one name are shown", shown.count("first-one") == 2, shown)
        check_that("a pattern variable is shown", "head" in shown, shown)
        # `CS$<>8__locals0` is Roslyn's: a closure's captured locals, which a
        # debugger shows as the fields below rather than under that name.
        check_that("no local is shown under a compiler's name",
                   not [n for n in shown
                        if ("__" in n or n.startswith("_")) and "$" not in n and "<" not in n], shown)
        check_that("the compiler's temporaries are hidden", any("loopcur" in n for n in hidden), hidden)
        check_that("the assembly's checksum is of the PDB", ["checksum", "true"] in facts, output)
        check_that("the assembly names the PDB's ID", ["id", "true"] in facts, output)

        # The fields of closures and state machines, which a debugger shows as
        # locals: `<name>5__N` under the name, anything else beginning `<>`
        # hidden, and a plain name as it is.
        def field_locals(facts):
            names = []
            for k, v in facts:
                if k != "field" or v.startswith("<>"):
                    continue
                m = re.fullmatch(r"<([^<>]+)>5__\d+", v)
                names.append(m.group(1) if m else v)
            return names

        fields = [v for k, v in facts if k == "field"]
        field_names = field_locals(facts)
        check_that("a captured local is shown as written", "is-big?" in field_names, fields)
        check_that("a seql's locals are shown as written",
                   all(n in field_names for n in ("next-pair", "state", "value")), fields)
        check_that("a seql's temporaries are hidden", any(v.startswith("<>h__") for v in fields), fields)
        # A captured parameter is the exception: its field and the parameter are
        # one string, and a parameter's name is how a keyword argument arrives.
        check_that("no field local is shown under a compiler's name",
                   not [n for n in field_names
                        if (re.search(r"__\d+$", n) or n.startswith("_")) and n != "bysubhowsubmuch"],
                   fields)

    facts, output = build_and_read(BJOROUTINE)
    if facts is None:
        check_that("the bjoroutine builds", False, output)
    else:
        lines = BJOROUTINE.read_text().splitlines()
        heads = [i + 1 for i, text in enumerate(lines) if text.startswith("(defbjo")]
        stops = [v.split(" ") for k, v in facts if k == "line"]
        check_that("a debugger stops in a bjoroutine only in its state machine",
                   {method for method, _ in stops} == {"MoveNext"}, stops)
        check_that("and only at the lines of the bjoroutines",
                   stops != [] and all(int(n) >= heads[0] and lines[int(n) - 1].strip() for _, n in stops), stops)
        # The fields of the first state machine, of `waits`: a slot each for the
        # awaiter, `unread` and `text`.
        fields = [v for k, v in facts if k == "field"]
        waits = fields[:fields.index("<>1__state", 1)] if fields.count("<>1__state") == 2 else []
        check_that("a local that is not read after an await is kept across it",
                   len([f for f in waits if f.startswith("<>s__")]) == 3, fields)
    remove_artifacts(BJOROUTINE)

    # The runtime is not the user's code: a step into a builtin steps over it,
    # under netcoredbg's rule for what counts. A runtime type or lambda without
    # `[NonUserCode]` is listed here.
    runtime = subprocess.run(["dotnet", "fsi", "TestFiles/pdb/nonuser.fsx", str(RUNTIME_DIR)],
                             capture_output=True, text=True)
    checked = [line.split(" ", 1)[1] for line in runtime.stdout.splitlines() if line.startswith("checked ")]
    check_that("the runtime's assemblies are looked at", "BjolangRuntime" in checked and "SchemeList" in checked,
               runtime.stdout + runtime.stderr)
    check_that("no runtime method is user code to a debugger",
               [line for line in runtime.stdout.splitlines() if line.startswith("user ")] == [],
               runtime.stdout)

    remove_artifacts(SOURCE)
    return "pdb", p_total, p_failed, p_failures




# --- Run everything ------------------------------------------------------
#
# Every phase starts with the numbered tests, and they all run at once: the
# numbered tests' compile, the error tests and the toolchain checks share the
# cores (see CompilerSlots). Each phase returns its results, and they are
# printed once the numbered tests are done. A phase that builds a file
# another phase builds works on a copy of it.
start_time = time.time()
phase_executor = ThreadPoolExecutor(max_workers=16)
phases = []

def start_phase(label, fn):
    print("-" * 50)
    print_color(BLUE, label)
    phases.append(phase_executor.submit(fn))

# Allt raderas före batchen, inte i den: en fil vars `.exe` ligger kvar från
# förra körningen skulle annars kunna se ut som byggd av den här.
for f in bjo_files:
    remove_artifacts(f)

# En klunga är hela grupper, så att en grupps filer kompileras i ordning och i
# samma process — det är där en `_lib.bjo` byggs som den efterföljande filen
# importerar. The numbered compile starts first and at priority 0: see
# CompilerSlots.
prefix_chunks = chunk(prefixes, MAX_JOBS)
file_chunks = [[f for prefix in pc for f in groups[prefix]] for pc in prefix_chunks]
numbered_compile = phase_executor.submit(batch_compile_parallel, file_chunks, tag="tests", priority=0)

if error_files:
    start_phase("Running error tests (must be rejected)...", run_error_tests)
if warning_files:
    start_phase("Running warning tests (must compile, and say so)...", run_warning_tests)
if raises_files:
    start_phase("Checking what definitions can raise...", run_raises_tests)

if not PROGRAMS_ONLY:
    if list(Path("TestFiles/repl").glob("*.in")) if Path("TestFiles/repl").exists() else []:
        start_phase("Running REPL sessions...", run_repl_tests)
    if list(Path("TestFiles/units").glob("*.units")) if Path("TestFiles/units").exists() else []:
        start_phase("Running unit solver scripts...", run_unit_solver_tests)
    start_phase("Checking that a build reproduces...", run_reproducibility)
    start_phase("Checking that a batch compiles each file as it compiles alone...", run_batch_matches_alone)
    if os.name != "nt":
        start_phase("Checking that a compile server compiles each file as it compiles alone...", run_server_matches_alone)
    start_phase("Checking that a changed dependency is rebuilt...", run_staleness)
    start_phase("Checking --check...", run_check_tests)
    start_phase("Checking debug symbols...", run_pdb_tests)
    start_phase("Checking how a program ends on a signal...", run_signal_tests)
    start_phase("Checking the machine code of float loops...", run_machine_code_tests)
    start_phase("Checking the steps of loops...", run_loop_step_tests)
    start_phase("Checking (std read) against the compiler's reader...", run_read_conformance)

# Paketproven startas här, samtidigt som testgrupperna, eftersom de är ett
# trettiotal kompileringar i följd. De rör ingenting som testgrupperna rör:
# de bygger under `.test-logs/packages` och läser bara standardbiblioteket.
packages_executor = ThreadPoolExecutor(max_workers=1)
packages_future = None if PROGRAMS_ONLY else packages_executor.submit(run_package_tests)

# Grafproven, avbrytningsproven, pipelineproven och stubbproven likaså, och
# provet med ett ändrat bibliotek, som arbetar i en egen kopia av det: fem
# följder av kompileringar, i var sitt träd under `.test-logs`, som bara
# läser standardbiblioteket. Startade efter de andra var de sviten sista fas.
graph_executor = ThreadPoolExecutor(max_workers=5)
graph_future = None if PROGRAMS_ONLY else graph_executor.submit(run_graph_tests)
cutoff_future = None if PROGRAMS_ONLY else graph_executor.submit(run_cutoff_tests)
pipeline_future = None if PROGRAMS_ONLY else graph_executor.submit(run_pipeline_tests)
stub_future = None if PROGRAMS_ONLY else graph_executor.submit(run_stub_tests)
stale_future = None if PROGRAMS_ONLY else graph_executor.submit(run_stale_library_tests)

print_color(BLUE, f"Running tests in parallel (max {MAX_JOBS} concurrent jobs)...")
print("-" * 50)

compiled = numbered_compile.result()

success_count = 0
fail_compile_count = 0
fail_run_count = 0
skipped_count = 0

compiled_failed = []
run_failed = []
skipped_list = []

group_futures = {}
with ThreadPoolExecutor(max_workers=MAX_JOBS) as executor:
    for prefix in prefixes:
        log_file = LOG_DIR / f"{prefix}.log"
        if log_file.exists():
            log_file.unlink()
        group_futures[executor.submit(run_prefix_group, prefix, log_file, compiled)] = prefix

    for future in as_completed(group_futures):
        prefix = group_futures[future]
        status = future.result()
        log_file = LOG_DIR / f"{prefix}.log"

        files_in_group = " ".join([os.path.basename(f) for f in groups[prefix]])

        if log_file.exists():
            with open(log_file, "r") as log:
                content = log.read()
        else:
            content = ""

        if status == 0:
            if "PASS" in content or "PASS_LIB" in content:
                print(f"  [{GREEN}PASS{NC}] Group {prefix}: {files_in_group}")
                success_count += 1
            elif "SKIP" in content:
                print(f"  [{YELLOW}SKIP{NC}] Group {prefix}: {files_in_group}")
                skipped_count += 1
                skipped_list.append(files_in_group)
            else:
                print(f"  [{GREEN}PASS{NC}] Group {prefix}: {files_in_group}")
                success_count += 1
        else:
            print(f"  [{RED}FAIL{NC}] Group {prefix}: {files_in_group}")
            if "FAIL_COMPILE" in content:
                fail_compile_count += 1
                match = re.search(r"FAIL_COMPILE:\s+(\S+)", content)
                if match:
                    compiled_failed.append(match.group(1))
            elif "FAIL_RUN" in content:
                fail_run_count += 1
                match = re.search(r"FAIL_RUN:\s+(\S+)", content)
                if match:
                    run_failed.append(match.group(1))
            else:
                fail_run_count += 1
                match = re.search(r"FAIL_LOGIC:\s+(\S+)", content)
                if match:
                    run_failed.append(f"{match.group(1)} (logic failure: contains 'FAILURE:')")


if not PROGRAMS_ONLY:
    print("-" * 50)
    print_color(BLUE, "Checking packages and roots, and graph builds...")
    phases += [packages_future, graph_future, cutoff_future, pipeline_future, stub_future, stale_future]

print("-" * 50)
print_color(BLUE, "Waiting for the other phases...")
error_total = error_failed = 0
error_failures = []
warning_total = warning_failed = 0
warning_failures = []
raises_total = raises_failed = 0
raises_failures = []

def print_per_file(files, failures):
    failed_names = {f.split(":", 1)[0] for f in failures}
    for bjo_file in files:
        name = Path(bjo_file).name
        if name in failed_names:
            print(f"  [{RED}FAIL{NC}] {name}")
        else:
            print(f"  [{GREEN}PASS{NC}] {name}")

package_total = package_failed = 0
package_failures = []
graph_total = graph_failed = 0
graph_failures = []
repl_total = repl_failed = 0
units_total = units_failed = 0
units_failures = []
repro_total = repro_failed = 0
batchsame_total = batchsame_failed = 0
batchsame_failures = []
serversame_total = serversame_failed = 0
serversame_failures = []
stale_total = stale_failed = 0
check_total = check_failed = 0
pdb_total = pdb_failed = 0
pdb_failures = []
signal_total = signal_failed = 0
machine_total = machine_failed = 0
machine_failures = []
steps_total = steps_failed = 0
steps_failures = []
signal_failures = []
read_total = read_failed = 0
read_failures = []
repl_failures, repro_failures, stale_failures = [], [], []
check_failures = []

for future in as_completed(phases):
    name, total, failed, failures = future.result()
    if name == "errors":
        error_total, error_failed, error_failures = total, failed, failures
        print_per_file(error_files, failures)
    elif name == "warnings":
        warning_total, warning_failed, warning_failures = total, failed, failures
        print_per_file(warning_files, failures)
    elif name == "raises":
        raises_total, raises_failed, raises_failures = total, failed, failures
        print_per_file(raises_files, failures)
    elif name == "repl":
        repl_total, repl_failed, repl_failures = total, failed, failures
        for in_file in list(Path("TestFiles/repl").glob("*.in")) if Path("TestFiles/repl").exists() else []:
            repl_name = in_file.stem
            if any(repl_name in f for f in repl_failures):
                print(f"  [{RED}FAIL{NC}] {repl_name}")
            else:
                print(f"  [{GREEN}PASS{NC}] {repl_name}")
    elif name == "units":
        units_total, units_failed, units_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] unit solver scripts")
        else:
            for f in units_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "repro":
        repro_total, repro_failed, repro_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] reproducibility checks")
        else:
            for f in repro_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "batchsame":
        batchsame_total, batchsame_failed, batchsame_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] each file of a batch compiles as it does alone")
        else:
            for f in batchsame_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "serversame":
        serversame_total, serversame_failed, serversame_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] a compile server compiles each file as it does alone")
        else:
            for f in serversame_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "staleness":
        stale_total, stale_failed, stale_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] staleness checks")
        else:
            for f in stale_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "check":
        check_total, check_failed, check_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] --check")
        else:
            for f in check_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "pdb":
        pdb_total, pdb_failed, pdb_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] debug symbols")
        else:
            for f in pdb_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "machine":
        machine_total, machine_failed, machine_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] float loops keep their sums in registers")
        else:
            for f in machine_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "steps":
        steps_total, steps_failed, steps_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] loops change their counters in place")
        else:
            for f in steps_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "signals":
        signal_total, signal_failed, signal_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] signals and exit")
        else:
            for f in signal_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "read":
        read_total, read_failed, read_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] (std read) reads as the compiler does")
        else:
            for f in read_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "packages":
        package_total, package_failed, package_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] packages and roots")
        else:
            for f in package_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name in ("graph", "cutoff", "pipeline", "stubs", "stale library"):
        graph_total += total
        graph_failed += failed
        graph_failures += failures
        if failed == 0:
            label = {"graph": "graph builds", "cutoff": "early cutoff", "pipeline": "pipelined graph builds",
                     "stale library": "a changed library", "stubs": "front ends with stubbed imports"}[name]
            print(f"  [{GREEN}PASS{NC}] {label}")
        else:
            for f in failures:
                print(f"  [{RED}FAIL{NC}] {f}")

phase_executor.shutdown()
end_time = time.time()
duration = end_time - start_time

print("-" * 50)
print("")
print_color(BLUE, "=== Summary ===")
print(f"Total groups:       {len(prefixes)}")
print(f"Skipped:            {skipped_count}")
print(f"Compile failures:   {fail_compile_count}")
print(f"Execution failures: {fail_run_count}")
print(f"Successful runs:    {success_count}")
if error_total > 0:
    print(f"Error tests:        {error_total - error_failed}/{error_total} rejected as expected")
if warning_total > 0:
    print(f"Warning tests:      {warning_total - warning_failed}/{warning_total} warned as expected")
if raises_total > 0:
    print(f"Raises tests:       {raises_total - raises_failed}/{raises_total} reported as expected")
if repl_total > 0:
    print(f"REPL sessions:      {repl_total - repl_failed}/{repl_total} match their transcript")
if units_total > 0:
    print(f"Unit solver:        {units_total - units_failed}/{units_total} match their transcript")
if batchsame_total > 0:
    print(f"Batch = alone:      {batchsame_total - batchsame_failed}/{batchsame_total} files compile as they do alone")
if serversame_total > 0:
    print(f"Server = alone:     {serversame_total - serversame_failed}/{serversame_total} files compile as they do alone")
if stale_total > 0:
    print(f"Staleness:          {stale_total - stale_failed}/{stale_total} rebuilt as expected")
if check_total > 0:
    print(f"--check:            {check_total - check_failed}/{check_total} checks behaved")
if pdb_total > 0:
    print(f"Debug symbols:      {pdb_total - pdb_failed}/{pdb_total} as a debugger should see them")
if signal_total > 0:
    print(f"Signals:            {signal_total - signal_failed}/{signal_total} ended as they should")
if steps_total > 0:
    print(f"Loop steps:         {steps_total - steps_failed}/{steps_total} are in place")
if machine_total > 0:
    print(f"Float loops:        {machine_total - machine_failed}/{machine_total} keep their sums in registers")
if read_total > 0:
    print(f"(std read):         {read_total - read_failed}/{read_total} files read as the compiler reads them")
if package_total > 0:
    print(f"Packages:           {package_total - package_failed}/{package_total} package rules held")
if graph_total > 0:
    print(f"Graph builds:       {graph_total - graph_failed}/{graph_total} graph rules held")
print(f"Total time:         {duration:.2f}s")
print("")

def print_failures(title, failures):
    if failures:
        print_color(RED, f"=== {title} ===")
        for failure in failures:
            print(f"  {failure}")
        print("")

print_failures("Error Test Failures", error_failures)
print_failures("Warning Test Failures", warning_failures)
print_failures("Raises Test Failures", raises_failures)
print_failures("REPL Session Failures", repl_failures)
print_failures("Unit Solver Failures", units_failures)
print_failures("Reproducibility Failures", repro_failures)
print_failures("Batch Versus Alone Failures", batchsame_failures)
print_failures("Server Versus Alone Failures", serversame_failures)
print_failures("Staleness Failures", stale_failures)
print_failures("--check Failures", check_failures)
print_failures("Debug Symbol Failures", pdb_failures)
print_failures("Signal Failures", signal_failures)
print_failures("Machine Code Failures", machine_failures)
print_failures("Loop Step Failures", steps_failures)
print_failures("(std read) Failures", read_failures)
print_failures("Package Failures", package_failures)
print_failures("Graph Build Failures", graph_failures)

if (error_failed or repl_failed or units_failed or repro_failed or batchsame_failed or serversame_failed or stale_failed or warning_failed or raises_failed or check_failed or pdb_failed or signal_failed or machine_failed or steps_failed or read_failed or package_failed or graph_failed) and not compiled_failed and not run_failed:
    sys.exit(1)
    
if compiled_failed or run_failed:
    print_color(RED, "=== Failure Details ===")
    for prefix in prefixes:
        log_file = LOG_DIR / f"{prefix}.log"
        if log_file.exists():
            content = log_file.read_text()
            if "FAIL_COMPILE" in content or "FAIL_RUN" in content or "FAIL_LOGIC" in content:
                print_color(YELLOW, f"Logs for Group {prefix}:")
                print(content)
                print("-" * 50)
    sys.exit(1)

print_color(GREEN, "All active tests compiled and ran successfully!")
sys.exit(0)
