#!/usr/bin/env python3
# check-determinism.py COMPILER TREE: checks that a graph build gives the same
# bytes in one process as on worker processes, new or kept from an earlier
# build.
#
# - Copies the .bjo files under src, and manifest.bjodat, to a new temporary directory, and
#   builds the dependencies of src/main.bjo there from scratch with COMPILER:
#   - BJOC_GRAPH_WORKERS=1: one process, in graph order;
#   - BJOC_GRAPH_WORKERS=4: new worker processes, each building the modules
#     it is given;
#   - twice on a compile server of its own (BJOLANG_SERVE=wait, with its
#     socket in a new XDG_RUNTIME_DIR), with 4 workers: the second build
#     runs on the workers the server kept from the first.
# - TREE is the Bjolang tree, whose standard library the builds link
#   (BJOLANG_HOME). The other builds start no compile server
#   (BJOLANG_SERVE=0).
# - A module's output must not depend on what else the process that built
#   it built before, in this build or an earlier one. Compares every .dll
#   and .bjoi of each build with those of the one-process build.
# - Prints each file that differs, or is missing from one build, and exits
#   with 1. Exits with 2 when a build fails, and with 0 otherwise.
#
# Used by the `test` task (tasks.bjo).
import glob
import os
import shutil
import subprocess
import sys
import tempfile

if len(sys.argv) != 3:
    print("usage: check-determinism.py COMPILER TREE", file=sys.stderr)
    sys.exit(2)

compiler = os.path.abspath(sys.argv[1])
tree = os.path.abspath(sys.argv[2])
here = os.path.dirname(os.path.abspath(__file__))


def build(work, workers, run_dir=None):
    """Builds the copy in `work` from scratch; returns its outputs by name.
    With `run_dir`, the build runs on the compile server whose socket is
    under it."""
    src = os.path.join(work, "src")
    for f in glob.glob(os.path.join(src, "**", "*"), recursive=True):
        if os.path.isfile(f) and not f.endswith(".bjo"):
            os.remove(f)
    env = dict(os.environ, BJOLANG_HOME=tree, BJOLANG_SERVE="0", BJOC_GRAPH_WORKERS=str(workers))
    if run_dir:
        env.update(BJOLANG_SERVE="wait", XDG_RUNTIME_DIR=run_dir)
    env.pop("BJOLANG_LIB", None)
    run = subprocess.run(
        ["dotnet", compiler, "--build-graph", "--quiet", "--deps-only", "--roots", os.path.join(work, ".bjo", "roots"),
         os.path.join(src, "main.bjo")],
        cwd=work, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    if run.returncode != 0:
        print(f"the build with {workers} worker(s){' on a server' if run_dir else ''} failed:\n{run.stdout[-4000:]}")
        sys.exit(2)
    out = {}
    for path in (glob.glob(os.path.join(src, "**", "*.dll"), recursive=True)
                 + glob.glob(os.path.join(src, "**", "*.bjoi"), recursive=True)):
        with open(path, "rb") as f:
            out[os.path.relpath(path, src)] = f.read()
    return out


work = tempfile.mkdtemp(prefix="bjoc-determinism-")
run_dir = tempfile.mkdtemp(prefix="bjoc-run-")
try:
    os.makedirs(os.path.join(work, "src"))
    os.makedirs(os.path.join(work, ".bjo"))
    for f in glob.glob(os.path.join(here, "src", "**", "*.bjo"), recursive=True):
        target = os.path.join(work, "src", os.path.relpath(f, os.path.join(here, "src")))
        os.makedirs(os.path.dirname(target), exist_ok=True)
        shutil.copy(f, target)
    shutil.copy(os.path.join(here, "manifest.bjodat"), work)
    with open(os.path.join(work, ".bjo", "roots"), "w") as f:
        f.write(f'(roots\n  (root (bjoc) "{os.path.join(work, "src")}"))\n')
    one = build(work, 1)
    others = [("new workers", build(work, 4)),
              ("a server's new workers", build(work, 4, run_dir)),
              ("a server's kept workers", build(work, 4, run_dir))]
    failed = False
    for what, out in others:
        for n in sorted(n for n in set(one) | set(out) if one.get(n) != out.get(n)):
            print(f"differs between one process and {what}: {n}")
            failed = True
    if failed:
        sys.exit(1)
    print(f"{len(one)} files are the same in one process, on new workers and on kept ones")
finally:
    subprocess.run(["pkill", "-f", "--", f"--serve {run_dir}/"])
    shutil.rmtree(work, ignore_errors=True)
    shutil.rmtree(run_dir, ignore_errors=True)
