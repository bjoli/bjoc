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

"""A deadline and a withdrawn request, in Go and Bjolang. The workloads are
specified in go/main.go's header.

    bench/nack/drive.py              # all cores
    bench/nack/drive.py --cores 4    # 4 whole cores, each program told so

Each trial runs every row once, so a change in the machine's load falls on all
of them. A run is one warm-up rep and REPS timed ones; a column is the median
over all reps, and `wall ms` has the lowest and highest too. `Go, same memory`
is Go with GOGC off and GOMEMLIMIT at the most memory Bjolang took in the
workload (see bench/service/drive.py). A rep with a timeout, a lost connection
or a dropped request fails the run.
"""
import argparse, os, statistics, subprocess, sys, tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
ROWS = [("within", "Bjolang, within", "bjo", "within"),
        ("within", "Bjolang, choose in sync", "bjo", "within-inline"),
        ("within", "Go, select", "go", "within"),
        ("nack", "Bjolang, with-nack", "bjo", "nack"),
        ("nack", "Go, abort channel", "go", "nack-abort"),
        ("nack", "Go, context", "go", "nack-ctx"),
        ("race", "Bjolang, with-nack", "bjo", "race"),
        ("race", "Go, abort channel", "go", "race-abort"),
        ("race", "Go, context", "go", "race-ctx")]


def build():
    subprocess.run(["go", "build", "-o", "nack", "."], cwd=os.path.join(HERE, "go"), check=True)
    compiler = os.environ.get("BJOLANG_COMPILER") or os.path.join(ROOT, "bin", "main.exe")
    subprocess.run(["dotnet", compiler, "nack.bjo"], cwd=os.path.join(HERE, "bjolang"), check=True,
                   stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL)


def run(lang, mode, args, env, prefix):
    """The reps of one run, each with the run's peak resident memory."""
    cmd = ["dotnet", os.path.join(HERE, "bjolang", "nack.exe")] if lang == "bjo" else [os.path.join(HERE, "go", "nack")]
    with tempfile.TemporaryFile("w+") as out:
        proc = subprocess.Popen(prefix + cmd + [mode] + args, env=env, stdin=subprocess.DEVNULL, stdout=out)
        _, status, usage = os.wait4(proc.pid, 0)
        proc.returncode = os.waitstatus_to_exitcode(status)
        if proc.returncode != 0:
            sys.exit(f"{lang} {mode} failed with {proc.returncode}")
        out.seek(0)
        reps = []
        for line in out:
            f = line.split()
            reps.append({f[i]: int(f[i + 1]) for i in range(2, len(f), 2)} | {"rss_kb": usage.ru_maxrss})
    for r in reps:
        if r["timeouts"] or r["lost"] or r["dropped"]:
            sys.exit(f"{lang} {mode}: {r}")
    return reps


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--cores", type=int, help="pin to this many whole cores")
    ap.add_argument("--clients", type=int, default=1000)
    ap.add_argument("--requests", type=int, default=1000)
    ap.add_argument("--reps", type=int, default=5)
    ap.add_argument("--trials", type=int, default=3)
    ap.add_argument("--no-build", action="store_true")
    a = ap.parse_args()
    if not a.no_build:
        build()
    env = dict(os.environ, DOTNET_gcServer="1", DOTNET_gcConcurrent="1", DOTNET_GCDynamicAdaptationMode="0")
    prefix = []
    if a.cores:
        env["GOMAXPROCS"] = env["DOTNET_PROCESSOR_COUNT"] = str(a.cores)
        prefix = ["taskset", "-c", ",".join(str(2 * i) for i in range(a.cores))]
    args = [str(a.reps), str(a.clients), str(a.requests)]
    got, peak = {}, {}
    for _ in range(a.trials):
        for work, label, lang, mode in ROWS:
            reps = run(lang, mode, args, env, prefix)
            got.setdefault((work, label), []).extend(reps)
            if lang == "bjo":
                peak[work] = max(peak.get(work, 0), reps[0]["rss_kb"])
            else:
                same = dict(env, GOGC="off", GOMEMLIMIT=f"{peak[work] // 1024}MiB")
                got.setdefault((work, label + ", same memory"), []).extend(run(lang, mode, args, same, prefix))
    n = a.clients * a.requests
    print(f"{a.clients} clients x {a.requests}; {f'{a.cores} cores' if a.cores else 'all cores'}; "
          f"median of {a.trials} x {a.reps} reps")
    print(f"{'':42}" + "".join(c.rjust(w) for c, w in (("wall ms", 9), ("(range)", 12), ("cpu ms", 8), ("p50 us", 8),
          ("p99 us", 8), ("p99.9 us", 9), ("B/op", 7), ("nacks/op", 9), ("gcs", 5), ("peak MB", 8))))
    for work in ("within", "nack", "race"):
        for (w, label), reps in got.items():
            if w != work:
                continue
            m = {k: statistics.median(r[k] for r in reps) for k in reps[0]}
            walls = [r["wall_ms"] for r in reps]
            print(f"{work:8}{label:34}{m['wall_ms']:9.0f}{f'{min(walls)}-{max(walls)}':>12}{m['cpu_ms']:8.0f}"
                  f"{m['p50_ns'] / 1000:8.0f}{m['p99_ns'] / 1000:8.0f}{m['p999_ns'] / 1000:9.0f}{m['alloc_b'] / n:7.0f}"
                  f"{m['nacks'] / n:9.2f}{m['gcs']:5.0f}{m['rss_kb'] / 1024:8.0f}")
        print()


if __name__ == "__main__":
    main()
