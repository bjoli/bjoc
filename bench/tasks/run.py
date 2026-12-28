#!/usr/bin/env python3
"""Times the Bjolang and the F# versions of each task, one after the other.

Usage: run.py [-n ROUNDS] [TASK ...]

Every program has to give the same answer to a task. The table has the best of
the rounds: the best warm call, the first call, which the JIT is part of, and
the bytes a call allocates.
"""
import argparse
import os
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
TASKS = ["grid", "ranges", "circuits", "calculator",
         "digits", "columns", "paths", "instructions", "updates",
         "words", "orders", "formulas", "life", "route",
         "machine", "clusters", "queens", "collatz", "spelling",
         "orderbook", "interp", "unicode"]
# Tasks that are only written as one normally would.
NORMAL_ONLY = {"words", "orders", "formulas", "life", "route",
               "machine", "clusters", "queens", "collatz", "spelling",
               "orderbook", "interp", "unicode"}
# Versions that only Bjolang has.
EXTRA = {"instructions": ["scan"], "route": ["persistent"]}
COMPILER = os.path.join(HERE, "..", "..", "bin", "main.exe")
PROGRAMS = {"bjolang": os.path.join(HERE, "bjolang", "main.exe"),
            "f#": os.path.join(HERE, "fsharp", "out", "tasks.dll")}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("-n", type=int, default=3)
    ap.add_argument("tasks", nargs="*", default=TASKS)
    args = ap.parse_args()
    subprocess.run([sys.executable, os.path.join(HERE, "inputs.py")], check=True)
    subprocess.run(["dotnet", COMPILER, "main.bjo"], cwd=os.path.join(HERE, "bjolang"), check=True,
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    subprocess.run(["dotnet", "build", "-c", "Release", "-o", "out"], cwd=os.path.join(HERE, "fsharp"),
                   check=True, stdout=subprocess.DEVNULL)
    print(f"{'':20}{'warm, ms':>18}{'':8}{'first call, ms':>18}{'KB a call':>18}")
    print(f"{'':20}" + f"{'bjolang':>9}{'f#':>9}" + f"{'ratio':>8}" + f"{'bjolang':>9}{'f#':>9}" * 2)
    for task in args.tasks:
        answers = set()
        for version in ["normal", *EXTRA.get(task, []), *([] if task in NORMAL_ONLY else ["fast"])]:
            programs = {name: program for name, program in PROGRAMS.items()
                        if name == "bjolang" or version not in EXTRA.get(task, [])}
            got = {name: [] for name in programs}
            for _ in range(args.n):
                for name, program in programs.items():
                    out = subprocess.run(["dotnet", program, task, version,
                                          os.path.join(HERE, "inputs", task + ".txt")],
                                         check=True, capture_output=True, text=True).stdout
                    answer, first, best, _, size = out.strip().split("|")
                    answers.add(answer)
                    got[name].append((float(best), float(first), int(size) / 1000))
            b, f = ([min(r[i] for r in got[name]) for i in range(3)] if name in got else None for name in PROGRAMS)
            cells = [f"{b[0]:9.3f}", f"{f[0]:9.3f}{b[0] / f[0]:8.2f}" if f else f"{'-':>9}{'-':>8}",
                     f"{b[1]:9.1f}", f"{f[1]:9.1f}" if f else f"{'-':>9}",
                     f"{b[2]:9.0f}", f"{f[2]:9.0f}" if f else f"{'-':>9}"]
            print(f"{task + ' ' + version:20}" + "".join(cells), flush=True)
        if len(answers) != 1:
            sys.exit(f"{task}: the answers differ: {answers}")


if __name__ == "__main__":
    main()
