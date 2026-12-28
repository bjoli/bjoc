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


def words(r):
    known = ["".join(r.choice("etaoinshrdlu") for _ in range(r.randrange(2, 9))) for _ in range(3000)]
    # The word of rank k about 1/k times as often as the first.
    text = r.choices(known, weights=[1 / (k + 1) for k in range(len(known))], k=20000)
    return " ".join(w.title() if r.random() < 0.1 else w for w in text)


def orders(r):
    regions = ["north", "south", "east", "west", "centre"]
    return "\n".join(f"customer{r.randrange(300)},{r.choice(regions)},product{r.randrange(50)},"
                     f"{r.randrange(1, 10)},{r.randrange(100, 10000)}" for _ in range(5000))


def formulas(r):
    def formula(depth):
        if depth == 0 or r.random() < 0.15:
            return r.choice(["x", "x", "0", "1", str(r.randrange(2, 100))])
        return f"({formula(depth - 1)}{r.choice('+*')}{formula(depth - 1)})"
    return "\n".join(formula(6) for _ in range(60))


def life(r):
    return "\n".join("".join("#" if r.random() < 0.35 else "." for _ in range(40)) for _ in range(40))


def route(r):
    return "\n".join("".join(str(r.randrange(1, 10)) for _ in range(100)) for _ in range(100))


def machine(r):
    return "\n".join(["cpy 1 a", "cpy 1 b", "cpy 18 d", "cpy a c", "inc a", "dec b", "jnz b -2",
                      "cpy c b", "dec d", "jnz d -6", "cpy 20 c", "cpy 11 d", "inc a", "dec d",
                      "jnz d -2", "dec c", "jnz c -5"])


def clusters(r):
    middles = [(r.random() * 100, r.random() * 100) for _ in range(8)]
    points = [(x + r.gauss(0, 8), y + r.gauss(0, 8)) for x, y in r.choices(middles, k=3000)]
    return "\n".join(f"{x:.4f},{y:.4f}" for x, y in points)


def queens(r):
    return "8"


def collatz(r):
    return "3000"


def spelling(r):
    known = sorted({"".join(r.choice("etaoinshrdlu") for _ in range(r.randrange(4, 11))) for _ in range(500)})

    def misspelled(w):
        for _ in range(2):
            i = r.randrange(len(w))
            w = r.choice([w[:i] + w[i + 1:], w[:i] + r.choice("etaoin") + w[i:], w[:i] + r.choice("etaoin") + w[i + 1:]])
        return w
    return " ".join(known) + "\n" + " ".join(misspelled(r.choice(known)) for _ in range(20))


def orderbook(r):
    lines = []
    next_id = 1
    mid = 1000
    for step in range(15000):
        if step % 20 == 0:
            mid = max(950, min(1050, mid + r.choice((-1, 0, 1))))
        if next_id > 50 and r.random() < 0.24:
            lo = max(1, next_id - 400)
            lines.append(f"C {r.randrange(lo, next_id)}")
        elif r.random() < 0.5:
            price = mid + r.randrange(-15, 4)
            lines.append(f"B {next_id} {price} {r.randrange(1, 51)}")
            next_id += 1
        else:
            price = mid + r.randrange(-3, 16)
            lines.append(f"S {next_id} {price} {r.randrange(1, 51)}")
            next_id += 1
    return "\n".join(lines)


def interp(r):
    return "\n".join([
        "(begin",
        "  (def fib (fn (n) (if (<= n 1) n (+ (fib (- n 1)) (fib (- n 2))))))",
        "  (def range (fn (lo hi) (if (>= lo hi) nil (cons lo (range (+ lo 1) hi)))))",
        "  (def map (fn (f xs) (if (null? xs) nil (cons (f (car xs)) (map f (cdr xs))))))",
        "  (def filter (fn (p xs)",
        "    (if (null? xs) nil",
        "      (if (p (car xs))",
        "        (cons (car xs) (filter p (cdr xs)))",
        "        (filter p (cdr xs))))))",
        "  (def foldl (fn (f acc xs)",
        "    (if (null? xs) acc (foldl f (f acc (car xs)) (cdr xs)))))",
        "  (def make-adder (fn (k) (fn (x) (+ x k))))",
        "  (def compose (fn (f g) (fn (x) (f (g x)))))",
        "  (def make-tree (fn (d v)",
        "    (if (= d 0) v (cons (make-tree (- d 1) (+ (* v 2) 1)) (make-tree (- d 1) (+ (* v 2) 2))))))",
        "  (def sum-tree (fn (t)",
        "    (if (pair? t) (+ (sum-tree (car t)) (sum-tree (cdr t))) t)))",
        "  (def add7 (make-adder 7))",
        "  (def transform (compose add7 (fn (x) (* x 3))))",
        "  (def xs (range 1 301))",
        "  (def evens (filter (fn (x) (= (* (/ x 2) 2) x)) xs))",
        "  (def total (foldl (fn (a b) (+ a b)) 0 (map transform evens)))",
        "  (+ (+ (fib 16) total) (sum-tree (make-tree 11 1))))",
    ])


def unicode(r):
    # Mix of Latin with diacritics & combining marks, Greek, Cyrillic, CJK, and emoji.
    latin = ["smörgås", "ångström", "överflöd", "kärlek", "blåbär", "äpple", "sjö", "trädgård",
             "café", "naïve", "résumé", "über", "schön", "a\u030anga", "o\u0308ra", "e\u0301cole"]
    greek = ["αθήνα", "λόγος", "κόσμος", "ψυχή", "φιλοσοφία", "σοφία", "θάλασσα", "ουρανός",
             "ημέρα", "νύχτα", "χρόνος", "μύθος"]
    cyrillic = ["привет", "москва", "книга", "звезда", "время", "дорога", "солнце", "город",
                "река", "лес", "зима", "весна"]
    cjk = ["東京", "京都", "大阪", "日本語", "図書館", "新幹線", "さくら", "花火", "山川", "青空"]
    emoji = ["😀", "🚀", "🇸🇪", "👨\u200d👩\u200d👧\u200d👦", "👍🏽", "🎉🔥", "☕️"]
    stems = latin + greek + cyrillic + cjk + emoji
    vocab = list(stems)
    while len(vocab) < 250:
        a, b = r.choice(latin + greek + cyrillic), r.choice(latin + cjk + emoji)
        vocab.append(a + "-" + b)
    words_out = []
    for w in r.choices(vocab, weights=[1 / (k + 1) for k in range(len(vocab))], k=8000):
        # Uppercase some words so case-lowering works across Latin, Greek, and Cyrillic.
        if r.random() < 0.25:
            w = w.upper()
        words_out.append(w)
    return " ".join(words_out)


os.makedirs(OUT, exist_ok=True)
for make in (grid, ranges, circuits, calculator, digits, columns, paths, instructions, updates,
             words, orders, formulas, life, route, machine, clusters, queens, collatz, spelling,
             orderbook, interp, unicode):
    with open(os.path.join(OUT, make.__name__ + ".txt"), "w") as f:
        f.write(make(random.Random(2025)) + "\n")
