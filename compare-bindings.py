#!/usr/bin/env python3
"""Compare bjoc's `bindings` output with the F# compiler's bindings log.

usage: compare-bindings.py FS_DIR BJOC_OUT [--kind KIND,...] [--show N]

KIND is ops (operators), modfun (module functions), builtins (methods of
BjolangRuntime), traits (the other methods of module assemblies: of impl
classes, trait interfaces and .NET traits' helpers, and the factories of
struct unions' cases), fields (fields and properties), ctors (constructors
and Deconstruct methods), all, or patterns.

A line that starts `pattern ` is a member a pattern reads. The F#
compiler's are what Roslyn lowers a C# pattern to, and bjoc's what the IL
of its decision trees reads, so the two are not compared: the other kinds
leave them out, and `patterns` lists bjoc's, with those it could not
resolve.

FS_DIR holds one ASSEMBLY.txt per compilation (BJOLANG_BINDINGS_OUT).
BJOC_OUT is `main.exe bindings FILE...` output. Each file's lines are
compared with the F# file named by its module key, else its file stem, as
multisets, restricted to the kind of line chosen.
"""
import collections
import os
import re
import sys

OP_METHOD = re.compile(r"^M:[^ (]*\.op_(?!Implicit|Explicit)[A-Za-z]+\(")


MODULE_FUNCTION = re.compile(r"^M:BjoMod\.[^ (]*_Module\.")


MADE_NAME = re.compile(r"__\d+")


def normal(line):
    """`line` with the numbers of made names (`T_t__1168`) left out: the
    two compilers count them differently."""
    return MADE_NAME.sub("__N", line)


def wanted_one(line, kind):
    if kind == "all":
        return True
    if kind == "ops":
        return line.startswith("op ") or bool(OP_METHOD.match(line))
    if kind == "modfun":
        return bool(MODULE_FUNCTION.match(line))
    if kind == "traits":
        return (line.startswith("M:BjoMod.") and not MODULE_FUNCTION.match(line)
                and ".#ctor(" not in line and ".Deconstruct(" not in line)
    if kind == "fields":
        return line.startswith("F:") or line.startswith("P:")
    if kind == "ctors":
        return ".#ctor(" in line or ".Deconstruct(" in line or line.startswith("member Deconstruct")
    if kind == "builtins":
        return line.startswith("M:BjolangRuntime.") and not OP_METHOD.match(line)
    raise SystemExit(f"unknown kind {kind}")


def wanted(line, kind):
    if line.startswith("pattern "):
        return False
    if line.startswith("UNRESOLVED"):
        return True
    return any(wanted_one(line, k) for k in kind.split(","))


def read_bjoc(path):
    files = []  # (path, key, lines, status)
    cur = None
    taking = False
    for raw in open(path, encoding="utf-8", errors="replace"):
        line = raw.rstrip("\n")
        if line.startswith("== "):
            cur = {"path": line[3:], "key": None, "lines": [], "status": "no module"}
            files.append(cur)
            taking = False
        elif cur is None:
            continue
        elif line.startswith("ASSEMBLY "):
            cur["key"] = line[9:]
            cur["status"] = "ok"
            taking = True
        elif line in ("IDLE", "PUBLISHED", "DIAGNOSTICS"):
            taking = False
        elif line == "NOT CHECKED":
            cur["status"] = "not checked"
        elif taking:
            cur["lines"].append(line)
    return files


def report_patterns(files, show):
    """bjoc's `pattern` lines, by member, and those it could not resolve."""
    lines = collections.Counter(
        normal(re.sub(r" @ .*$", "", l))[len("pattern "):]
        for f in files for l in f["lines"] if l.startswith("pattern "))
    unresolved = {l: n for l, n in lines.items() if l.startswith("UNRESOLVED")}
    print(f"{sum(lines.values())} pattern lines, {len(lines)} distinct; "
          f"{sum(unresolved.values())} unresolved")
    for l, n in sorted(unresolved.items(), key=lambda x: -x[1])[:max(show, 15)]:
        print(f"  {n:6} {l}")
    print("top members:")
    for l, n in lines.most_common(max(show, 15)):
        print(f"  {n:6} {l}")


def main():
    args = sys.argv[1:]
    kind = "ops"
    show = 5
    if "--kind" in args:
        i = args.index("--kind"); kind = args[i + 1]; del args[i:i + 2]
    if "--show" in args:
        i = args.index("--show"); show = int(args[i + 1]); del args[i:i + 2]
    fs_dir, bjoc_out = args

    files = read_bjoc(bjoc_out)
    if kind == "patterns":
        report_patterns(files, show)
        return
    missing_total = collections.Counter()
    extra_total = collections.Counter()
    matched = 0
    same = 0
    unmatched = []
    shown = 0
    for f in files:
        if f["status"] != "ok":
            unmatched.append((f["path"], f["status"]))
            continue
        stem = os.path.splitext(os.path.basename(f["path"]))[0]
        candidates = [f["key"] + ".txt", stem + ".txt"]
        fs_path = next((os.path.join(fs_dir, c) for c in candidates if os.path.exists(os.path.join(fs_dir, c))), None)
        if fs_path is None:
            unmatched.append((f["path"], "no F# log"))
            continue
        matched += 1
        fs = collections.Counter(normal(l) for l in open(fs_path, encoding="utf-8").read().splitlines() if wanted(l, kind))
        bj = collections.Counter(normal(l) for l in f["lines"] if wanted(l, kind))
        missing = fs - bj
        extra = bj - fs
        if not missing and not extra:
            same += 1
            continue
        missing_total.update(missing)
        extra_total.update(extra)
        if shown < show:
            shown += 1
            print(f"--- {f['path']} ({os.path.basename(fs_path)})")
            for l, n in sorted(missing.items()):
                print(f"  F# only x{n}: {l}")
            for l, n in sorted(extra.items()):
                print(f"  bjoc only x{n}: {l}")

    print()
    print(f"{matched} files compared, {same} the same, {len(unmatched)} not compared")
    print(f"F# only: {sum(missing_total.values())} lines; bjoc only: {sum(extra_total.values())} lines")
    print("top F# only:")
    for l, n in missing_total.most_common(15):
        print(f"  {n:6} {l}")
    print("top bjoc only:")
    for l, n in extra_total.most_common(15):
        print(f"  {n:6} {l}")
    reasons = collections.Counter(s for _, s in unmatched)
    print("not compared:", dict(reasons))


if __name__ == "__main__":
    main()
