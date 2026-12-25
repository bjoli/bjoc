#!/usr/bin/env python3
"""Writes the inputs the tasks are timed on to inputs/, the same ones each time."""
import os
import random

HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.join(HERE, "inputs")


def grid(r):
    return "\n".join("".join("@" if r.random() < 0.62 else "." for _ in range(300)) for _ in range(300))


def ranges(r):
    los = [r.randrange(10**14) for _ in range(180)]
    lines = [f"{lo}-{lo + r.randrange(10**12)}" for lo in los]
    return "\n".join(lines + [""] + [str(r.randrange(10**14)) for _ in range(1000)])


def circuits(r):
    return "\n".join(",".join(str(r.randrange(100000)) for _ in range(3)) for _ in range(1000))


def calculator(r):
    return "[/3] [*9] [9] [*7] [bksp] [oct] [0->3] [1->9] [7]"


def digits(r):
    return "\n".join("".join(r.choice("123456789") for _ in range(100)) for _ in range(200))


def columns(r):
    rows = ["", "", "", ""]
    for _ in range(1000):
        numbers = [str(r.randrange(1, 10 ** r.randrange(1, 5))) for _ in range(3)]
        width = max(map(len, numbers))
        left = r.random() < 0.5
        for i, n in enumerate(numbers):
            rows[i] += (n.ljust(width) if left else n.rjust(width)) + " "
        rows[3] += r.choice("+*").ljust(width) + " "
    return "\n".join(row[:-1] for row in rows)


def paths(r):
    # Layers of devices, each with outputs in the next two.
    layers = [["".join(r.choice("bcdefghij") for _ in range(4)) + str(n) for _ in range(20)] for n in range(30)]
    layers[0][0], layers[5][0], layers[10][0], layers[20][0] = "svr", "you", "fft", "dac"
    lines = []
    for n, layer in enumerate(layers):
        after = [d for later in layers[n + 1:n + 3] for d in later] or ["out"]
        lines += [f"{d}: " + " ".join(sorted(set(r.choices(after, k=3)))) for d in layer]
    r.shuffle(lines)
    return "\n".join(lines)


def instructions(r):
    def piece():
        x, y = r.randrange(1, 1000), r.randrange(1, 1000)
        return r.choice([f"mul({x},{y})"] * 6 + ["do()", "don't()", f"mul({x}, {y})", f"mul[{x},{y}]", "mul(", "why()",
                                                 "from()", "%&>", "select(4,8)", "}", "~", "^", "'", "who()?"])
    return "\n".join("".join(piece() for _ in range(350)) for _ in range(6))


def updates(r):
    pages = r.sample(range(10, 100), 49)
    rules = [f"{a}|{b}" for i, a in enumerate(pages) for b in pages[i + 1:]]
    r.shuffle(rules)
    lines = []
    for _ in range(200):
        update = sorted(r.sample(pages, r.randrange(5, 24, 2)), key=pages.index)
        if r.random() < 0.5:
            r.shuffle(update)
        lines.append(",".join(map(str, update)))
    return "\n".join(rules + [""] + lines)


os.makedirs(OUT, exist_ok=True)
for make in (grid, ranges, circuits, calculator, digits, columns, paths, instructions, updates):
    with open(os.path.join(OUT, make.__name__ + ".txt"), "w") as f:
        f.write(make(random.Random(2025)) + "\n")
