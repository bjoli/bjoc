#!/usr/bin/env python3
"""Talks to the language server as an editor would, over stdin and stdout,
and checks what it answers. One server process for every case, so that a
second check in the same process is tested too.

    tests/lsp/smoke.py   # the installed bjoc: bin/main.exe --lsp

BJOLANG_LSP is the command that starts another server, split at spaces:
BJOLANG_LSP="dotnet src/main.exe --lsp" for the bjoc this tree builds.
"""

import json
import os
import subprocess
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SERVER = (os.environ.get("BJOLANG_LSP") or f"dotnet {os.path.join(ROOT, 'bin', 'main.exe')} --lsp").split()


def frame(message):
    body = json.dumps(message).encode()
    return b"Content-Length: %d\r\n\r\n" % len(body) + body


def read(stream):
    length = None
    while True:
        line = stream.readline()
        if not line:
            raise EOFError("server closed stdout")
        line = line.strip()
        if not line:
            break
        name, _, value = line.decode().partition(":")
        if name.lower() == "content-length":
            length = int(value)
    return json.loads(stream.read(length))


class Server:
    def __init__(self):
        self.proc = subprocess.Popen(
            SERVER, stdin=subprocess.PIPE, stdout=subprocess.PIPE
        )
        self.next_id = 0
        # Notifications read while waiting for something else: a check that
        # fell due can publish between a request and its answer.
        self.pending = []

    def send(self, method, params=None, request=False):
        message = {"jsonrpc": "2.0", "method": method, "params": params or {}}
        if request:
            self.next_id += 1
            message["id"] = self.next_id
        self.proc.stdin.write(frame(message))
        self.proc.stdin.flush()
        if not request:
            return None
        while True:
            answer = read(self.proc.stdout)
            if answer.get("id") == self.next_id:
                return answer
            self.pending.append(answer)

    def change(self, uri, text, version):
        self.send(
            "textDocument/didChange",
            {"textDocument": {"uri": uri, "version": version}, "contentChanges": [{"text": text}]},
        )

    def published(self, uri):
        """The diagnostics for `uri` among the notifications already read, as
        a list of their diagnostics lists, and takes them out."""
        mine = [
            m for m in self.pending
            if m.get("method") == "textDocument/publishDiagnostics" and m["params"]["uri"] == uri
        ]
        self.pending = [m for m in self.pending if m not in mine]
        return [m["params"]["diagnostics"] for m in mine]

    def next_diagnostics(self, uri):
        """The next diagnostics published for `uri`, waiting for them if
        none has come yet."""
        earlier = self.published(uri)
        if earlier:
            return earlier[0]
        while True:
            message = read(self.proc.stdout)
            if message.get("method") == "textDocument/publishDiagnostics" and message["params"]["uri"] == uri:
                return message["params"]["diagnostics"]
            self.pending.append(message)

    def diagnostics_after(self, method, uri, text=None):
        doc = {"uri": uri}
        if text is not None:
            doc.update(languageId="bjolang", version=1, text=text)
        self.published(uri)  # anything older is not the answer to this
        self.send(method, {"textDocument": doc})
        return self.next_diagnostics(uri)


failures = 0

# SMOKE_ONLY names the sections to run, separated by commas, such as
# SMOKE_ONLY=completing,renaming. The diagnostics at the start always run.
ONLY = [n for n in os.environ.get("SMOKE_ONLY", "").split(",") if n]


def wanted(section):
    return not ONLY or section in ONLY


def expect(name, ok, detail=""):
    global failures
    print(("ok: " if ok else "FAIL: ") + name + ("" if ok else f"\n  {detail}"))
    if not ok:
        failures += 1


BROKEN = """(import (std prelude))

(: main (-> (IArray string) int))
(defun (main args)
  (+ 1 "two"))
"""

FIXED = """(import (std prelude))

(: main (-> (IArray string) int))
(defun (main args)
  (+ 1 2))
"""

UNCLOSED = """(import (std prelude))

(defun (main args)
  (+ 1 2)
"""

SYMBOLS = """(import (std prelude))

(type (: Shape (Union (Circle int) (Square int) Empty)))
(type (: Point (Record (: x int) (: y int))))

(def/trait (Area %a)
  (: area (-> %a int)))

(impl (Area Shape)
  (defun (area s)
    (match s
      ((Circle r) (* 3 (* r r)))
      ((Square a) (* a a))
      (Empty 0))))

(def unit-size 1)

(: double (-> int int))
(defun (double n) (* 2 n))

(: main (-> (IArray string) int))
(defun (main args)
  (double (area (Circle unit-size)))
  (list-map double (list 1 2 3))
  0)
"""


def position_of(text, needle, nth=0, offset=1):
    """The LSP position `offset` characters into the `nth` occurrence of
    `needle` in `text`."""
    at = -1
    for _ in range(nth + 1):
        at = text.index(needle, at + 1)
    at += offset
    line = text.count("\n", 0, at)
    return {"line": line, "character": at - (text.rfind("\n", 0, at) + 1)}


def line_of(text, needle):
    return text.count("\n", 0, text.index(needle))


def names(symbols):
    return [(s["name"], names(s.get("children", []))) for s in symbols]


def symbols_and_definitions(server, tmp):
    path = os.path.join(tmp, "symbols.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(SYMBOLS)
    server.diagnostics_after("textDocument/didOpen", uri, SYMBOLS)

    found = server.send("textDocument/documentSymbol", {"textDocument": {"uri": uri}}, request=True)["result"]
    expect(
        "the outline",
        names(found)
        == [
            ("Shape", [("Circle", []), ("Square", []), ("Empty", [])]),
            ("Point", [("x", []), ("y", [])]),
            ("Area", [("area", [])]),
            ("impl (Area Shape)", [("area", [])]),
            ("unit-size", []),
            ("double", []),
            ("main", []),
        ],
        names(found),
    )

    def definition(text, needle, offset=1):
        answer = server.send(
            "textDocument/definition",
            {"textDocument": {"uri": uri}, "position": position_of(text, needle, 0, offset)},
            request=True,
        )
        return answer["result"]

    d = definition(SYMBOLS, "(double (area")
    expect(
        "a name defined in the file",
        d and d["uri"] == uri and d["range"]["start"]["line"] == line_of(SYMBOLS, "(defun (double"),
        d,
    )
    d = definition(SYMBOLS, "(Circle unit-size")
    expect(
        "a constructor",
        d and d["range"]["start"]["line"] == line_of(SYMBOLS, "(type (: Shape"),
        d,
    )
    d = definition(SYMBOLS, "(list-map")
    # The prelude's definitions are in (std prelude core), which it re-exports.
    expect("a name from the prelude", d and d["uri"].endswith("/lib/std/prelude/core.bjo"), d)
    # `n` is a parameter: it goes to where the parameter is written.
    d = definition(SYMBOLS, "(* 2 n)", 5)
    expect(
        "a parameter goes to the parameter",
        d and d["range"]["start"] == position_of(SYMBOLS, "(defun (double n)", 0, 15),
        d,
    )

    # A module of an (under ...) is searched as if it were imported on its
    # own, and so is one with a modifier on it.
    grouped = "(import (under (std) fmt (only hashset hashset-length vec->hashset)))\n(defun (main) (hashset-length (vec->hashset [1 2])))\n"
    grouped_path = os.path.join(tmp, "grouped.bjo")
    grouped_uri = "file://" + grouped_path
    with open(grouped_path, "w") as f:
        f.write(grouped)
    server.diagnostics_after("textDocument/didOpen", grouped_uri, grouped)
    d = server.send(
        "textDocument/definition",
        {"textDocument": {"uri": grouped_uri}, "position": position_of(grouped, "(hashset-length", 0, 1)},
        request=True,
    )["result"]
    expect("a name from a module of an (under ...)", d and d["uri"].endswith("/lib/std/hashset.bjo"), d)

    def hover(text, needle, offset=1):
        answer = server.send(
            "textDocument/hover",
            {"textDocument": {"uri": uri}, "position": position_of(text, needle, 0, offset)},
            request=True,
        )
        result = answer["result"]
        return result["contents"]["value"] if result else None

    h = hover(SYMBOLS, "(double (area")
    expect(
        "hover: the declaration and the head",
        h and "(: double (-> int int))" in h and "(defun (double n))" in h,
        h,
    )
    h = hover(SYMBOLS, "(Circle unit-size")
    expect("hover: a constructor's case and type", h and "(Circle int)" in h and "A case of `Shape`" in h, h)
    h = hover(SYMBOLS, "(list-map")
    expect(
        "hover: the prelude's doc",
        h and "Applies a function to each element of a list." in h and "**Parameters**" in h,
        h,
    )
    h = hover(SYMBOLS, "(* 2 n)", 5)
    expect("hover: a parameter says whose", h and "*A parameter of `double`.*" in h, h)

    # Unsaved: the buffer gains a definition the file on disk does not have.
    changed = SYMBOLS + "\n(defun (triple n) (* 3 n))\n(def nine (triple 3))\n"
    server.send(
        "textDocument/didChange",
        {"textDocument": {"uri": uri, "version": 2}, "contentChanges": [{"text": changed}]},
    )
    d = definition(changed, "(triple 3)")
    expect(
        "the buffer, not the file",
        d and d["range"]["start"]["line"] == line_of(changed, "(defun (triple"),
        d,
    )
    found = server.send("textDocument/documentSymbol", {"textDocument": {"uri": uri}}, request=True)["result"]
    expect("the outline follows the buffer", [n for n, _ in names(found)][-2:] == ["triple", "nine"], names(found))

    # Half typed: the outline stays as it was rather than emptying.
    server.send(
        "textDocument/didChange",
        {"textDocument": {"uri": uri, "version": 3}, "contentChanges": [{"text": changed + "(defun (half"}]},
    )
    found = server.send("textDocument/documentSymbol", {"textDocument": {"uri": uri}}, request=True)["result"]
    expect(
        "a half-typed form is read as if closed",
        [n for n, _ in names(found)][-3:] == ["triple", "nine", "half"],
        names(found),
    )

    # A stray closer cannot be mended by closing: the last outline stays.
    server.send(
        "textDocument/didChange",
        {"textDocument": {"uri": uri, "version": 4}, "contentChanges": [{"text": changed + ")"}]},
    )
    found = server.send("textDocument/documentSymbol", {"textDocument": {"uri": uri}}, request=True)["result"]
    expect(
        "text that does not read keeps the last outline",
        [n for n, _ in names(found)][-3:] == ["triple", "nine", "half"],
        names(found),
    )

    server.diagnostics_after("textDocument/didClose", uri)


DOCUMENTED = """(import (std prelude))

(:doc #:file "documented.bjodoc")

(: squeeze (-> int int int int))
(defun (squeeze lo hi x) (max lo (min hi x)))

(: main (-> (IArray string) int))
(defun (main args) (squeeze 0 10 12))
"""

DOCUMENTED_DOC = '''(:doc squeeze
  (summary "@code{x}, kept @strong{between} @em{lo} and hi.")
  (arg lo "The least.")
  (arg hi "The most.")
  (arg x "The value.")
  (returns "One of: @itemlist{@item{@code{lo}} @item{@code{hi}} @item{x}}")
  (example """
    (squeeze 0 10 12)   ; 10
    """))
'''


def documented(server, tmp):
    path = os.path.join(tmp, "documented.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(DOCUMENTED)
    with open(os.path.join(tmp, "documented.bjodoc"), "w") as f:
        f.write(DOCUMENTED_DOC)
    found = server.diagnostics_after("textDocument/didOpen", uri, DOCUMENTED)
    expect("the documented file checks", found == [], found)

    answer = server.send(
        "textDocument/hover",
        {"textDocument": {"uri": uri}, "position": position_of(DOCUMENTED, "(squeeze 0")},
        request=True,
    )
    h = answer["result"]["contents"]["value"] if answer["result"] else None
    expect(
        "hover: a doc from a .bjodoc, its markup as Markdown",
        h
        and "`x`, kept **between** *lo* and hi." in h
        and "- `lo`: The least." in h
        and "**Returns** One of:\n- `lo`\n- `hi`\n- x" in h
        and "(squeeze 0 10 12)   ; 10" in h,
        h,
    )
    server.diagnostics_after("textDocument/didClose", uri)


CONSTRAINED = """(import (std prelude)
        (std datetime))

(def/trait (Sized %a)
  (: size (-> %a int)))

(impl (Sized string)
  (defun (size s) (string-length s)))

(: (-> %a int) (where (Sized %a)))
(defun (twice x) (* 2 (size x)))

(: main (-> (IArray string) int))
(defun (main args)
  (ignore (+milliseconds (now) 5L))
  (twice "ab"))
"""


def constrained(server, tmp):
    path = os.path.join(tmp, "constrained.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(CONSTRAINED)
    found = server.diagnostics_after("textDocument/didOpen", uri, CONSTRAINED)
    expect("the constrained file checks", found == [], found)

    def hover(needle):
        answer = server.send(
            "textDocument/hover",
            {"textDocument": {"uri": uri}, "position": position_of(CONSTRAINED, needle)},
            request=True,
        )
        return answer["result"]["contents"]["value"] if answer["result"] else None

    h = hover("(twice \"ab")
    expect(
        "hover: a nameless signature with a where clause, named",
        h and "(: twice (-> %a int) (where (Sized %a)))" in h and "(defun (twice x))" in h,
        h,
    )
    h = hover("(+milliseconds")
    expect(
        "hover: an imported one with a where clause",
        h and "(: +milliseconds (-> %a long %a) (where (TimeArith %a)))" in h,
        h,
    )
    server.diagnostics_after("textDocument/didClose", uri)


COMPLETING = """(import (std prelude))

(defun (list-unwind xs) xs)

(: main (-> (IArray string) int))
(defun (main args)
  ;; list-u
  (list-u
"""


def completing(server, tmp):
    path = os.path.join(tmp, "completing.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(COMPLETING)
    server.diagnostics_after("textDocument/didOpen", uri, COMPLETING)

    def complete(needle, nth=0):
        at = position_of(COMPLETING, needle, nth, len(needle))
        answer = server.send(
            "textDocument/completion", {"textDocument": {"uri": uri}, "position": at}, request=True
        )
        return at, answer["result"]["items"]

    at, items = complete("(list-u", 0)
    labels = {i["label"]: i for i in items}
    expect(
        "completion: the file's own name and the prelude's",
        "list-unwind" in labels and "list-unfold" in labels,
        sorted(labels)[:20],
    )
    expect(
        "completion: only names starting with the word's first letter, in either case",
        all(l[0] in "lL" for l in labels),
        sorted(labels)[:20],
    )
    own = labels.get("list-unwind", {})
    expect(
        "completion: the item replaces the whole word",
        own.get("textEdit", {}).get("range", {}).get("start") == {"line": at["line"], "character": at["character"] - 6},
        own,
    )
    expect(
        "completion: the file's own names sort first",
        own.get("sortText", "").startswith("1") and labels["list-unfold"]["sortText"].startswith("2"),
        (own.get("sortText"), labels.get("list-unfold", {}).get("sortText")),
    )

    resolved = server.send("completionItem/resolve", labels["list-unfold"], request=True)["result"]
    doc = resolved.get("documentation", {}).get("value", "")
    expect("completion: resolve adds the doc", "A list generated from a state." in doc, doc)

    _, items = complete(";; list-u")
    expect("completion: none in a comment", items == [], [i["label"] for i in items][:10])

    # A builtin: no source to define it, but a type and a doc.
    seq_text = COMPLETING.replace("(list-u\n", "(seq-unfold\n")
    server.send(
        "textDocument/didChange",
        {"textDocument": {"uri": uri, "version": 2}, "contentChanges": [{"text": seq_text}]},
    )
    answer = server.send(
        "textDocument/hover",
        {"textDocument": {"uri": uri}, "position": position_of(seq_text, "(seq-unfold")},
        request=True,
    )
    h = answer["result"]["contents"]["value"] if answer["result"] else None
    expect(
        "hover: a builtin's type and doc",
        h and "(: seq-unfold (->" in h and "A sequence generated from a state, lazily." in h,
        h,
    )
    server.diagnostics_after("textDocument/didClose", uri)


BASE_MODULE = """(export deep-base)

(: (-> int int))
(defun (deep-base n) n)
"""

OFFERING_MODULE = """(import "base.bjo")

(export alpha beta Shape area Box get-size)
(re-export deep-base)

(type (: Shape (Union (Circle int) Empty)))
(type (: Box (Record (: size int) (: alpha int))))

(def/trait (Area %a)
  (: area (-> %a int))
  (: border (-> %a int)))

(impl (Area Shape)
  (defun (area s) 1)
  (defun (border s) 2))

(: (-> int int))
(defun (alpha n) n)

(: (-> int int))
(defun (beta n) (hidden n))

(: (-> Box int))
(defun (get-size b) (record-ref b size))

(: (-> int int))
(defun (hidden n) n)
"""

THROUGH_MODULE = """(import "offering.bjo")

(export through)

(: (-> int int))
(defun (through n) (alpha n))
"""


def importing(server, tmp):
    """Names are found as the compiler applies the imports: export lists,
    modifiers and re-exports."""
    for name, text in [("base.bjo", BASE_MODULE), ("offering.bjo", OFFERING_MODULE), ("through.bjo", THROUGH_MODULE)]:
        with open(os.path.join(tmp, name), "w") as f:
            f.write(text)
    path = os.path.join(tmp, "importing.bjo")
    uri = "file://" + path
    version = 1

    def opened(text):
        """The file with `text`, as an edit of the buffer."""
        nonlocal version
        version += 1
        server.change(uri, text, version)
        return text

    def definition(text, needle, offset=1, nth=0):
        """The file and line `needle` goes to, or None."""
        d = server.send(
            "textDocument/definition",
            {"textDocument": {"uri": uri}, "position": position_of(text, needle, nth, offset)},
            request=True,
        )["result"]
        return d and (os.path.basename(d["uri"]), d["range"]["start"]["line"])

    def labels(text, needle, offset=None):
        at = position_of(text, needle, 0, len(needle) if offset is None else offset)
        items = server.send(
            "textDocument/completion", {"textDocument": {"uri": uri}, "position": at}, request=True
        )["result"]["items"]
        return {i["label"] for i in items}

    def at(needle):
        return ("offering.bjo", line_of(OFFERING_MODULE, needle))

    start = "(import (std prelude))\n"
    server.diagnostics_after("textDocument/didOpen", uri, start)

    t = opened('(import "offering.bjo")\n(def a (alpha 1))\n(def h (hidden 1))\n(def b (deep-base 1))\n(def s (Circle 1))\n(def w (border s))\n')
    expect("imports: an exported name", definition(t, "(alpha 1") == at("(defun (alpha"), definition(t, "(alpha 1"))
    expect("imports: a name its module does not export is not found", definition(t, "(hidden 1") is None,
           definition(t, "(hidden 1"))
    expect("imports: a re-exported name goes to its definition",
           definition(t, "(deep-base 1") == ("base.bjo", line_of(BASE_MODULE, "(defun (deep-base")),
           definition(t, "(deep-base 1"))
    expect("imports: a type brings its constructors", definition(t, "(Circle 1") == at("(type (: Shape"),
           definition(t, "(Circle 1"))
    expect("imports: an exported method brings its trait's others", definition(t, "(border s") == at("  (: border"),
           definition(t, "(border s"))
    found = labels(t, "(hidden")
    expect("imports: completion leaves out what is not exported", "hidden" not in found, sorted(found))

    t = opened('(import (only "offering.bjo" alpha))\n(def a (alpha 1))\n(def b (beta 1))\n(def s (Circle 1))\n')
    expect("imports: only lets a listed name through", definition(t, "(alpha 1") == at("(defun (alpha"))
    expect("imports: only withholds a type's constructors", "Circle" not in labels(t, "(Ci"), sorted(labels(t, "(Ci")))
    expect("imports: completion follows only",
           "alpha" in labels(t, "(alpha") and "beta" not in labels(t, "(beta"), sorted(labels(t, "(beta")))

    t = opened('(import (except "offering.bjo" beta))\n(def a (alpha 1))\n(def b (beta 1))\n')
    expect("imports: completion follows except",
           "alpha" in labels(t, "(alpha") and "beta" not in labels(t, "(beta"), sorted(labels(t, "(beta")))

    t = opened('(import (rename "offering.bjo" (alpha first-one)))\n(def a (first-one 1))\n(def b (alpha 1))\n')
    expect("imports: a renamed name goes to its definition", definition(t, "(first-one 1") == at("(defun (alpha"),
           definition(t, "(first-one 1"))
    expect("imports: completion offers the new name",
           "first-one" in labels(t, "(def a (first") and "alpha" not in labels(t, "(def b (al"))

    t = opened('(import (prefix "offering.bjo" "o-"))\n(def a (o-alpha 1))\n(def s (o-Circle 1))\n')
    expect("imports: a prefixed name", definition(t, "(o-alpha 1") == at("(defun (alpha"), definition(t, "(o-alpha 1"))
    expect("imports: a prefixed constructor", definition(t, "(o-Circle 1") == at("(type (: Shape"),
           definition(t, "(o-Circle 1"))
    expect("imports: completion offers prefixed names", "o-alpha" in labels(t, "(def a (o-al"))

    # Imports of an import are not in scope.
    t = opened('(import "through.bjo")\n(def a (through 1))\n(def b (alpha 1))\n')
    expect("imports: completion offers nothing an import only uses",
           "through" in labels(t, "(def a (th") and "alpha" not in labels(t, "(def b (al"))

    # In the import form, what its module exports.
    t = opened('(import (only "offering.bjo" alpha get))\n(def a 1)\n')
    found = labels(t, " get")
    expect("imports: in an import form, the module's exports", found == {"get-size"}, sorted(found))
    expect("imports: a name in an import form goes to its definition",
           definition(t, " alpha get", 2) == at("(defun (alpha"), definition(t, " alpha get", 2))

    # `alpha` is both a function and a field of `Box`.
    t = opened('(import "offering.bjo")\n(def b (Box (size 1) (alpha 2)))\n(def f (record-ref b alpha))\n(def c (alpha 3))\n')
    field = at("(type (: Box")
    expect("imports: a name in a construction goes to the field", definition(t, "(alpha 2") == field,
           definition(t, "(alpha 2"))
    expect("imports: a name in record-ref goes to the field", definition(t, "record-ref b alpha", 14) == field,
           definition(t, "record-ref b alpha", 14))
    expect("imports: elsewhere it is the function", definition(t, "(alpha 3") == at("(defun (alpha"),
           definition(t, "(alpha 3"))

    server.diagnostics_after("textDocument/didClose", uri)


LOCALS = """(import (std prelude))

(: total (-> (List int) int int))
(defun (total xs (: bonus int))
  (def base 10)
  (let ((doubled (list-map (fun (x) (* 2 x)) xs))
        (count 0))
    (match doubled
      ((Cons first rest) (+ first bonus base count))
      (Nil (loop (:for y xs)
                 (:acc sum (summing (+ y bonus)))
                 => sum)))))

(: shadow (-> int int))
(defun (shadow v)
  (let ((v (+ v 1)))
    v))

(: typing (-> int int))
(defun (typing amount)
  (let ((amplified (* amount 2)))
    (+ am
"""


def adding_imports(server, tmp):
    """Names nothing imports: the actions and completions that import them."""

    def errors(diagnostics):
        return [d["message"].splitlines()[0] for d in diagnostics if d["severity"] == 1]

    count = 0

    def case(text, needle, offset=1):
        """`text` opened in a file of its own, with its actions at `needle`,
        as titles and edits, and its errors."""
        nonlocal count
        count += 1
        path = os.path.join(tmp, f"adding{count}.bjo")
        uri = "file://" + path
        # The build of the imports reads the file from disk.
        with open(path, "w") as f:
            f.write(text)
        found = server.diagnostics_after("textDocument/didOpen", uri, text)
        at = position_of(text, needle, 0, offset)
        params = {"textDocument": {"uri": uri}, "range": {"start": at, "end": at}, "context": {"diagnostics": []}}
        actions = server.send("textDocument/codeAction", params, request=True)["result"] or []
        return uri, [(a["title"], a["edit"]["changes"][uri]) for a in actions], errors(found)

    def leads_to(name, text, needle, title, part):
        """The action `title` at `needle` gives a text that holds `part` and
        checks without errors."""
        uri, found, _ = case(text, needle)
        titles = [t for t, _ in found]
        expect(f"adding imports: {name}: offered once", titles.count(title) == 1, titles)
        edited = applied(text, dict(found).get(title, []))
        expect(f"adding imports: {name}: the edit", part in edited, edited)
        server.change(uri, edited, 2)
        left = errors(server.next_diagnostics(uri))
        expect(f"adding imports: {name}: the result checks", left == [], left)
        server.diagnostics_after("textDocument/didClose", uri)

    body = "\n(def numbers (vec->hashset [1 2]))\n"
    plain = "(import (std prelude))\n" + body
    leads_to("a module", plain, "(vec->hashset", "Import (std hashset)",
             "(import (std prelude))\n(import (std hashset))\n")
    leads_to("one name", plain, "(vec->hashset", "Import vec->hashset from (std hashset)",
             "(import (std prelude))\n(import (only (std hashset) vec->hashset))\n")
    leads_to("a file with no import", ";; Numbers.\n(export numbers)\n(: (HashSet int))" + body,
             "(vec->hashset", "Import (std hashset)", "(export numbers)\n\n(import (std hashset))\n")
    leads_to("an import with only", "(import (only (std hashset) hashset-empty?))\n" + body,
             "(vec->hashset", "Add vec->hashset to the import of (std hashset)",
             "(only (std hashset) hashset-empty? vec->hashset)")
    leads_to("an import with except", "(import (except (std hashset) vec->hashset))\n" + body,
             "(vec->hashset", "Import vec->hashset from (std hashset)", "(only (std hashset) vec->hashset)")
    leads_to("a constructor", '(import (std prelude))\n\n(def j (JsonStr "a"))\n', "(JsonStr",
             "Import Json from (text json)", "(import (only (text json) Json))")
    leads_to("a type", "(import (std prelude))\n\n(: size (-> (HashSet int) int))\n(defun (size s) 1)\n",
             "(HashSet", "Import HashSet from (std hashset)", "(only (std hashset) HashSet)")

    uri, found, _ = case("(import (std prelude))\n\n(defun (f vec->hashset)\n  (vec->hashset 1))\n", "  (vec->hashset", 4)
    expect("adding imports: nothing is offered for a parameter",
           not any("mport" in t for t, _ in found), found)
    uri, found, _ = case("(import (std prelude))\n\n(def names '(vec->hashset))\n(def n (+ 1 #t))\n", "(vec->hashset", 2)
    expect("adding imports: nothing is offered for quoted data", not any("mport" in t for t, _ in found), found)
    uri, found, _ = case("(import (std prelude))\n\n(def n (no-such-name-anywhere 1))\n", "(no-such", 2)
    expect("adding imports: nothing is offered for a name no module has", found == [], found)

    # Completion offers the name with the edit that imports it.
    text = "(import (std prelude))\n\n(def numbers (vec->hashs))\n"
    uri, _, _ = case(text, "(vec->hashs")
    items = server.send(
        "textDocument/completion",
        {"textDocument": {"uri": uri}, "position": position_of(text, "(vec->hashs", 0, 11)},
        request=True,
    )["result"]["items"]
    chosen = [i for i in items if i["label"] == "vec->hashset"]
    expect("adding imports: completion offers an unimported name once", len(chosen) == 1, chosen)
    if chosen:
        edited = applied(text, chosen[0].get("additionalTextEdits", []))
        expect("adding imports: and imports it", "(import (std hashset))\n" in edited or
               "(import (only (std hashset) vec->hashset))\n" in edited, chosen[0])
        resolved = server.send("completionItem/resolve", chosen[0], request=True)["result"]
        expect("adding imports: and shows its documentation", bool(resolved.get("documentation")), resolved)
    in_scope = [i for i in items if i["label"] == "vec-map"]
    expect("adding imports: a name in scope gets no import",
           all("additionalTextEdits" not in i for i in in_scope), in_scope)


def locals_(server, tmp):
    path = os.path.join(tmp, "locals.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(LOCALS)
    server.diagnostics_after("textDocument/didOpen", uri, LOCALS)

    def ask(method, needle, offset=1, nth=0):
        at = position_of(LOCALS, needle, nth, offset)
        return server.send(method, {"textDocument": {"uri": uri}, "position": at}, request=True)["result"]

    def goes_to(needle, target, target_offset, offset=1, nth=0):
        d = ask("textDocument/definition", needle, offset, nth)
        return d and d["range"]["start"] == position_of(LOCALS, target, 0, target_offset), d

    cases = [
        ("a parameter", "bonus base", "(: bonus int)", 3),
        ("a def in the body", "base count", "(def base", 5),
        ("a let binding", "doubled\n", "(doubled (list-map", 1),
        ("a fun's parameter", "x)) xs", "(fun (x)", 6),
        ("a match pattern's variable", "first bonus", "(Cons first", 6),
        ("a loop variable, from its :acc", "y bonus", "(:for y", 6),
        ("an accumulator, from =>", "sum)))))", "(:acc sum", 6),
        ("the inner of two of a name", "v))\n", "((v (+ v 1)))", 2),
        ("the outer, in the inner's value", "v 1)", "(shadow v)", 8),
    ]
    for name, needle, target, target_offset in cases:
        ok, d = goes_to(needle, target, target_offset, 0)
        expect("local definition: " + name, ok, d)

    h = ask("textDocument/hover", "bonus base", 0)
    h = h and h["contents"]["value"]
    expect("local hover: a typed parameter shows its type", h and "(: bonus int)" in h and "A parameter of `total`" in h, h)
    h = ask("textDocument/hover", "first bonus", 0)
    h = h and h["contents"]["value"]
    expect("local hover: a pattern shows the pattern", h and "(Cons first rest)" in h and "`match` pattern" in h, h)

    # Completion while the form is being typed: the locals of `typing`, and
    # nothing of `total`'s.
    at = position_of(LOCALS, "(+ am", 0, 5)
    items = server.send("textDocument/completion", {"textDocument": {"uri": uri}, "position": at}, request=True)["result"]["items"]
    labels = {i["label"]: i for i in items}
    expect(
        "local completion: what is in scope, first",
        labels.get("amount", {}).get("sortText", "").startswith("0")
        and labels.get("amplified", {}).get("sortText", "").startswith("0"),
        sorted((l, i["sortText"]) for l, i in labels.items())[:10],
    )
    expect("local completion: another function's locals are not", "doubled" not in labels and "bonus" not in labels, sorted(labels)[:10])
    doc = labels.get("amplified", {}).get("documentation", {}).get("value", "")
    expect("local completion: its doc comes along", "(amplified (* amount 2))" in doc, doc)
    server.diagnostics_after("textDocument/didClose", uri)


BINDERS = """(import (std prelude))

(: pairs (-> (List (Tuple int int)) (List int)))
(defun (pairs ps)
  (list-map (fun ((Tuple a b)) (+ a b)) ps))

(: swap (-> (Tuple int int) int))
(defun (swap (Tuple p q))
  (- q p))

(: unpack (-> (Tuple int int) int))
(defun (unpack pair)
  (let (((lo hi) pair))
    (- hi lo)))

(: countdown (-> int int))
(defun (countdown n)
  (defun (down k) (if (= k 0) (up k) (down (- k 1))))
  (defun (up k) k)
  (down n))

(: spliced (-> int int))
(defun (spliced n)
  (begin (def twice (* 2 n)))
  (def* (thrice (* 3 n)) ((Some s) (first (list n)) :leave (other (+ other 1))))
  (def (Some t) (first (list n)) :leave (missing (- missing 1)))
  (+ twice thrice s t))

(: doubled (-> (List int) (List int)))
(defun (doubled xs)
  (loop (:for x xs) (:as y (* 2 x)) (:acc acc (listing y)) => (first acc)))

(: named (-> (List int) int))
(defun (named xs)
  (loop go (:for x xs) (:with total 0 total) (:do (go #:total (+ total x))) => total))

(: viewed (-> string int))
(defun (viewed s)
  (match s
    ((:view string-length len) len)))

(: opened (-> string int))
(defun (opened p)
  (with-open ((r (open p)) (w (wrap r)))
    0))

(: averages (-> (List (List int)) (List int)))
(defun (averages rows)
  (loop (:for row rows)
        (:subloop (:for y row) (:acc s (summing y)) => (avg (* 2 s)))
        (:acc out (listing avg))))

(: lengths (-> (List string) (List int)))
(defun (lengths ws)
  {listing (string-length w) (:for w ws)})
"""


def binders_(server, tmp):
    path = os.path.join(tmp, "binders.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(BINDERS)
    server.diagnostics_after("textDocument/didOpen", uri, BINDERS)

    def definition(needle, offset, nth=0):
        at = position_of(BINDERS, needle, nth, offset)
        return server.send("textDocument/definition", {"textDocument": {"uri": uri}, "position": at}, request=True)["result"]

    # (case, use, offset into it, binding, offset into it)
    cases = [
        ("a fun's pattern parameter", "(+ a b)", 3, "((Tuple a b))", 8),
        ("a defun's pattern parameter", "(- q p)", 3, "(Tuple p q)", 9),
        ("a let's tuple of plain names, its first", "(- hi lo)", 6, "((lo hi)", 2),
        ("a local defun calls itself", "(down (- k", 1, "(defun (down k)", 8),
        ("a local defun calls a later one", "(up k) (down", 1, "(defun (up k)", 8),
        ("a def in a begin, after it", "(+ twice", 3, "(def twice", 5),
        ("a def* clause's name", "thrice s t", 0, "(thrice (* 3", 1),
        ("a def* clause's pattern", "s t))", 0, "((Some s)", 7),
        ("a pattern def, after it", "s t))", 2, "(def (Some t)", 11),
        ("a :leave arm of a def*", "(+ other", 3, "(other (+", 1),
        ("a :leave arm of a def", "(- missing", 3, "(missing (-", 1),
        ("an :as variable", "(listing y)", 9, "(:as y", 5),
        ("a named loop's name", "(go #:total", 1, "loop go", 5),
        ("a :view pattern's variable", "len)))", 0, "len) len", 0),
        ("with-open: a later value sees an earlier binding", "(wrap r)", 6, "((r (open", 2),
        ("a :subloop's => name", "(listing avg)", 9, "(avg (* 2 s))", 1),
    ]
    for name, needle, offset, target, target_offset in cases:
        d = definition(needle, offset)
        ok = d and d["uri"] == uri and d["range"]["start"] == position_of(BINDERS, target, 0, target_offset)
        expect("binder: " + name, ok, d)

    # Not binders: a function called in a loop's =>, in a comprehension's
    # head, and as a :view's step.
    for name, needle, offset in [
        ("a function in a loop's =>", "(first acc)", 1),
        ("a function in a comprehension's head", "(string-length w)", 1),
        ("a :view's step", "string-length len", 0),
    ]:
        d = definition(needle, offset)
        expect("not a binder: " + name, d and d["uri"] != uri, d)
    server.diagnostics_after("textDocument/didClose", uri)


DECLARATIONS = """(import (std prelude))

(def/grammar Proc
  (Proc (List Item))
  (Item (:or (: Sym symbol) (: Sub (Item ...)))))

(def (Some found) (first (list 1)))
(def (lo hi) (Tuple 1 2))
(def* (one 1) ((Tuple two three) (Tuple 2 3)))
(:alias uno one)
(def/unit ft "3048|10000 m")

(: use (-> int))
(defun (use)
  (match (Sub Nil) ((Sym _) found) (_ (+ lo hi one two three uno))))
"""


def declarations(server, tmp):
    path = os.path.join(tmp, "declarations.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(DECLARATIONS)
    server.diagnostics_after("textDocument/didOpen", uri, DECLARATIONS)

    found = server.send("textDocument/documentSymbol", {"textDocument": {"uri": uri}}, request=True)["result"]
    expect(
        "outline: a grammar, pattern defs, def*, an alias and a unit",
        names(found)
        == [
            ("Proc", []),
            ("Item", [("Sym", []), ("Sub", [])]),
            ("found", []),
            ("lo", []),
            ("hi", []),
            ("one", []),
            ("two", []),
            ("three", []),
            ("uno", []),
            ("ft", []),
            ("use", []),
        ],
        names(found),
    )

    def definition(needle, offset, nth=0):
        at = position_of(DECLARATIONS, needle, nth, offset)
        return server.send("textDocument/definition", {"textDocument": {"uri": uri}, "position": at}, request=True)["result"]

    for name, needle, offset, target, target_offset in [
        ("a grammar's case", "(Sub Nil)", 1, "(: Sub", 3),
        ("a grammar's case in a pattern", "(Sym _)", 1, "(: Sym", 3),
        ("a pattern def's variable", "found) (_", 0, "(Some found)", 6),
        ("a def*'s pattern clause", "three uno", 0, "two three)", 4),
        ("an alias", "uno))))", 0, "(:alias uno", 8),
    ]:
        d = definition(needle, offset)
        ok = d and d["uri"] == uri and d["range"]["start"] == position_of(DECLARATIONS, target, 0, target_offset)
        expect("top-level definition: " + name, ok, d)

    at = position_of(DECLARATIONS, "(def/unit", 0, 4)
    items = server.send("textDocument/completion", {"textDocument": {"uri": uri}, "position": at}, request=True)["result"]["items"]
    labels = {i["label"] for i in items}
    expect("completion: def/grammar and def/unit are special forms", {"def/grammar", "def/unit"} <= labels, sorted(labels)[:20])
    server.diagnostics_after("textDocument/didClose", uri)


INFERRED = """(import (std prelude))

(: total (-> (List int) int))
(defun (total xs)
  (let ((pairs (list-map (fun (x) (Tuple x "s")) xs)))
    (match (first pairs)
      ((Some (Tuple n label)) (+ n (string-count label)))
      (None (loop (:for y xs) (:acc sum (summing y)) => sum)))))

(: lengths (-> (Vec string) (Vec int)))
(defun (lengths names)
  (defun (twice s) (* 2 (string-count s)))
  (vec-map twice names))

(: annotated (-> int int))
(defun (annotated k)
  (def (: m int) (+ k 1))
  (def bumped (+ m 1))
  bumped)

(def numbers (list 4 5 6))
"""

# One declaration that does not check, and one that does.
INFERRED_BROKEN = INFERRED.replace('(Tuple x "s")', '(+ x "s")')

# The same, with what `pairs` holds changed and not saved.
INFERRED_EDITED = INFERRED.replace('(Tuple x "s")', '(Tuple x 2.5)').replace("(string-count label)", "1")


def inferred(server, tmp):
    path = os.path.join(tmp, "inferred.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(INFERRED)
    found = server.diagnostics_after("textDocument/didOpen", uri, INFERRED)
    # Warnings there are: its functions are not exported, and nothing calls them.
    errors = [d for d in found if d["severity"] == 1]
    expect("inferred: the file checks", errors == [], json.dumps(errors, indent=1))

    def hover(text, needle, offset=1, nth=0):
        at = position_of(text, needle, nth, offset)
        h = server.send("textDocument/hover", {"textDocument": {"uri": uri}, "position": at}, request=True)["result"]
        return h and h["contents"]["value"]

    cases = [
        ("a parameter without a type", "xs)\n", "(: xs (List int))"),
        ("a let binding", "pairs (list-map", "(: pairs (List (Tuple int string)))"),
        ("a fun's parameter, at a use", "x \"s\"", "(: x int)"),
        ("a match pattern's variable", "n label)", "(: n int)"),
        ("another, at a use", "label)))", "(: label string)"),
        ("a loop variable", "y xs)", "(: y int)"),
        ("a local defun, at a use", "twice names", "(: twice (-?-> string int))"),
        ("a local defun's parameter", "s)))\n  (vec-map", "(: s string)"),
    ]
    for name, needle, wanted in cases:
        h = hover(INFERRED, needle, 0)
        expect("inferred hover: " + name, h and wanted in h, h)

    h = hover(INFERRED, "(def numbers", 5)
    expect("inferred hover: a top-level def with no signature shows the type inferred",
           h and "(: numbers (List int))" in h, h)

    # The status bar shows a hover's first line, so it has to be the type. The
    # prelude writes its signatures nameless, above the definition.
    h = hover(INFERRED, "(list-map")
    expect(
        "hover: a nameless signature, shown with the name, first",
        h and h.split("\n")[1].startswith("(: list-map (-> (-?-> %a %b) (List %a) (List %b)))"),
        h,
    )
    expect(
        "inferred hover: a generic function, at this use",
        h and "At this use" in h and "(: list-map (-> (-> int (Tuple int string)) (List int) (List (Tuple int string))))" in h,
        h,
    )

    def hints(text):
        """Each hint as (the text before it on its line, its label)."""
        lines = text.split("\n")
        whole = {"start": {"line": 0, "character": 0}, "end": {"line": len(lines), "character": 0}}
        found = server.send("textDocument/inlayHint", {"textDocument": {"uri": uri}, "range": whole}, request=True)["result"]
        return [(lines[h["position"]["line"]][: h["position"]["character"]], h["label"]) for h in found]

    found = hints(INFERRED)
    labels = {before.split()[-1].lstrip("("): label for before, label in found}
    expect(
        "inlay hints: a type after each local's binding",
        labels.get("pairs") == ": (List (Tuple int string))"
        and labels.get("x") == ": int"
        and labels.get("n") == ": int"
        and labels.get("label") == ": string"
        and labels.get("y") == ": int"
        and labels.get("s") == ": string",
        found,
    )
    expect(
        "inlay hints: a def and a defun in a body, at their names",
        labels.get("bumped") == ": int" and labels.get("twice") == ": (-?-> string int)",
        found,
    )
    expect(
        "inlay hints: none for a top-level function's parameters",
        "xs" not in labels and "names" not in labels and "k" not in labels,
        found,
    )
    expect("inlay hints: none where the type is written", "m" not in labels, found)

    # An edit not checked yet, between `y` and `s`: the hints before it
    # stay, and the one after it waits for the check.
    edited = INFERRED.replace("(defun (lengths names)", "(defun (lengths  names)")
    server.change(uri, edited, 2)
    labels = {before.split()[-1].lstrip("("): label for before, label in hints(edited)}
    expect(
        "inlay hints: before an unchecked edit they stay, after it they wait",
        labels.get("y") == ": int" and "s" not in labels,
        labels,
    )
    server.next_diagnostics(uri)
    labels = {before.split()[-1].lstrip("("): label for before, label in hints(edited)}
    expect("inlay hints: after the check, all of them", labels.get("s") == ": string", labels)

    # A type error in `total`: `lengths` still has its types, and `total`'s
    # names have none rather than wrong ones.
    server.change(uri, INFERRED_BROKEN, 3)
    server.next_diagnostics(uri)
    h = hover(INFERRED_BROKEN, "twice names", 0)
    expect("inferred hover: another declaration's error leaves this one's", h and "(: twice (-?-> string int))" in h, h)
    h = hover(INFERRED_BROKEN, "pairs (list-map", 0)
    expect("inferred hover: a declaration that failed has none", h and "(: pairs" not in h, h)

    # Hovered straight after typing, before the check would have run: the
    # hover checks first, and the types are of the text as it stands.
    server.change(uri, INFERRED_EDITED, 4)
    h = hover(INFERRED_EDITED, "pairs (list-map", 0)
    expect("inferred hover: an unsaved edit is checked first", h and "(: pairs (List (Tuple int double)))" in h, h)
    server.diagnostics_after("textDocument/didClose", uri)


FIELDS = """(type (: Leg (Record (: distance double) (: name string))))
(type (: Pos (Struct (: x int) (: y int))))

(:doc Leg
  (summary "A part of a trip.")
  (field distance "How far it goes.")
  (field name "Where it ends."))

(: far? (-> Leg bool))
(defun (far? leg) (> (.distance leg) 10.0))

(: across (-> Pos int))
(defun (across p) (+ (.x p) (.y p)))
"""


# Each function has one mistake, at a form that the text alone does not show
# the end of.
RANGES = """(import (std prelude))

(: (-> int int))
(defun (takes-int n) n)

(: (-> int))
(defun (quoted)
  (takes-int '(1 2)))

(: (-> int))
(defun (array)
  (takes-int #[1 2 3]))

(: (-> int))
(defun (interpolated)
  (takes-int #"a ${(int->string 1)} b"))

(: (-> (Option int) int))
(defun (pattern o)
  (match o
    ((Some "x") 1)
    (_ 0)))

(: (-> int string))
(defun (returned n)
  (println "working")
  (+ n 1))

(defun (main) 0)
"""

INCLUDED = """(: (-> int string))
(defun (from-include n)
  (+ n 1))
"""

INCLUDES = """(import (std prelude))
(include "ranges-included.bjo")

(defun (main) (println (from-include 1)) 0)
"""


def ranges(server, tmp):
    """A diagnostic is marked from where the compiler's range starts to where
    it ends, and one in another file names the place there."""
    path = os.path.join(tmp, "ranges.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(RANGES)
    found = server.diagnostics_after("textDocument/didOpen", uri, RANGES)
    errors = [d for d in found if d["severity"] == 1]

    def marked(needle, length=None):
        at = position_of(RANGES, needle, 0, 0)
        end = {"line": at["line"], "character": at["character"] + (length or len(needle))}
        return any(d["range"]["start"] == at and d["range"]["end"] == end for d in errors)

    detail = json.dumps([d["range"] for d in errors])
    expect("ranges: a quoted list is marked whole", marked("'(1 2)"), detail)
    expect("ranges: an array literal is marked whole", marked("#[1 2 3]"), detail)
    expect("ranges: an interpolated string is marked whole", marked('#"a ${(int->string 1)} b"'), detail)
    expect("ranges: a pattern is marked, not its match", marked('"x"'), detail)
    expect("ranges: what a function returns is marked at its last form", marked("(+ n 1))", 7), detail)

    included = os.path.join(tmp, "ranges-included.bjo")
    with open(included, "w") as f:
        f.write(INCLUDED)
    path = os.path.join(tmp, "ranges-includes.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(INCLUDES)
    found = server.diagnostics_after("textDocument/didOpen", uri, INCLUDES)
    errors = [d for d in found if d["severity"] == 1]
    related = [r for d in errors for r in d.get("relatedInformation", [])]
    detail = json.dumps(errors, indent=1)
    expect("ranges: an error of an included file is on the first line", any(d["range"]["start"]["line"] == 0 for d in errors), detail)
    expect(
        "ranges: and names the place in that file",
        any(
            r["location"]["uri"].endswith("/ranges-included.bjo")
            and r["location"]["range"]["start"] == {"line": 2, "character": 2}
            and r["location"]["range"]["end"] == {"line": 2, "character": 9}
            for r in related
        ),
        detail,
    )


HELPED = """(import (std prelude))

(: (-> int int (#:scale int) (#:label string) int))
(defun (area width height #:scale 1 #:label "a")
  (* scale (* width height)))

(: (-> int #:rest int int))
(defun (total first #:rest more) first)

(defun (main)
  (println (int->string (area 2 3 #:scale 4)))
  (println (int->string (total 1 2 3)))
  (println (int->string (string-length (string-append "a" "b"))))
  (println (int->string (area 2 (if #t 3 4))))
  0)
"""


def helping(server, tmp):
    """Signature help: the function of the call the cursor is in, and which
    of its parameters is being written."""
    path = os.path.join(tmp, "helped.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(HELPED)
    found = server.diagnostics_after("textDocument/didOpen", uri, HELPED)
    errors = [d for d in found if d["severity"] == 1]
    expect("signature help: the file checks", errors == [], json.dumps(errors, indent=1))

    def help_after(needle, nth=0):
        at = position_of(HELPED, needle, nth, len(needle))
        return server.send("textDocument/signatureHelp", {"textDocument": {"uri": uri}, "position": at}, request=True)["result"]

    def marked(h):
        """The text of the parameter that is marked, or None."""
        if not h or "activeParameter" not in h:
            return None
        signature = h["signatures"][0]
        first, last = signature["parameters"][h["activeParameter"]]["label"]
        return signature["label"][first:last]

    h = help_after("(area ")
    expect(
        "signature help: a definition's head as written",
        h and h["signatures"][0]["label"] == '(area width height #:scale 1 #:label "a")',
        h,
    )
    expect("signature help: the first parameter", marked(h) == "width", h)
    expect("signature help: its declaration is the documentation",
           h and "(: area (-> int int (#:scale int) (#:label string) int))" in h["signatures"][0]["documentation"]["value"], h)
    expect("signature help: the second parameter", marked(help_after("(area 2 ")) == "height")
    expect("signature help: while an argument is written", marked(help_after("(area 2")) == "width")
    expect("signature help: the value of a keyword", marked(help_after("(area 2 3 #:scale ")) == "#:scale 1")
    expect("signature help: the keyword itself", marked(help_after("(area 2 3 #:scale")) == "#:scale 1")
    expect("signature help: after a keyword and its value, none is marked", marked(help_after("(area 2 3 #:scale 4")) == "#:scale 1")
    expect("signature help: a rest parameter", marked(help_after("(total 1 2 ")) == "#:rest more")
    h = help_after('(string-append "a" ')
    expect(
        "signature help: the innermost call, of a function of the prelude",
        h and "string-append" in h["signatures"][0]["label"] and h.get("activeParameter") == 1,
        h,
    )
    h = help_after("(area 2 (if #t ")
    expect(
        "signature help: a special form is passed over",
        h and h["signatures"][0]["label"].startswith("(area ") and marked(h) == "height",
        h,
    )
    h = help_after("(defun (main)")
    expect("signature help: none outside a call", h is None, h)


UNFORMATTED = """(import (std prelude))

(defun (main)
(println "a")
      0)
"""

FORMATTED = """(import (std prelude))

(defun (main)
  (println "a")
  0)
"""


def formatting(server, tmp):
    """Formatting: the whole text, as `bjo fmt` lays it out."""
    path = os.path.join(tmp, "formatted.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(UNFORMATTED)
    server.diagnostics_after("textDocument/didOpen", uri, UNFORMATTED)

    def formatted():
        return server.send(
            "textDocument/formatting",
            {"textDocument": {"uri": uri}, "options": {"tabSize": 2, "insertSpaces": True}},
            request=True,
        )

    answer = formatted()
    edits = answer.get("result")
    expect("formatting: one edit", edits is not None and len(edits) == 1, answer)
    if edits:
        expect("formatting: of the whole text", edits[0]["range"] == {"start": {"line": 0, "character": 0}, "end": {"line": 5, "character": 0}}, edits)
        expect("formatting: as bjo fmt lays it out", edits[0]["newText"] == FORMATTED, edits[0]["newText"])

    server.change(uri, FORMATTED, 2)
    server.next_diagnostics(uri)
    answer = formatted()
    expect("formatting: no edit for a text that is laid out", answer.get("result") == [], answer)

    server.change(uri, "(defun (main)\n", 3)
    server.next_diagnostics(uri)
    answer = formatted()
    expect("formatting: a text that does not read is refused, with why", "never closed" in answer.get("error", {}).get("message", ""), answer)


def slow_text(probe):
    """A file whose check takes a second or more: many small functions. The
    last one binds `probe` to a local, for a hover of its type."""
    parts = ["(import (std prelude))\n"]
    for i in range(2500):
        parts.append(f"(: (-> int int))\n(defun (f{i} n) (if (> n {i}) (+ n {i}) (* n 2)))\n")
    parts.append(f"(defun (main)\n  (let ((probed {probe}))\n    (ignore probed)\n    0))\n")
    return "\n".join(parts)


def responding(server, tmp):
    """A check runs on a thread of its own: a request that does not need it
    is answered while it runs, and one that does is answered when it ends."""
    import time
    path = os.path.join(tmp, "slow.bjo")
    uri = "file://" + path
    first = slow_text("1")
    with open(path, "w") as f:
        f.write(first)
    started = time.time()
    found = server.diagnostics_after("textDocument/didOpen", uri, first)
    check_time = time.time() - started
    errors = [d for d in found if d["severity"] == 1]
    expect("responding: the slow file checks", errors == [], json.dumps(errors[:2], indent=1))
    print(f"    the check takes {check_time:.2f} s")
    expect("responding: the file is slow enough for the test to mean something", check_time > 0.5, f"{check_time:.2f} s")

    # A change, and the check of it starts after the pause. While it runs:
    second = slow_text('"text"')
    server.published(uri)
    server.change(uri, second, 2)
    time.sleep(0.55)
    started = time.time()
    symbols = server.send("textDocument/documentSymbol", {"textDocument": {"uri": uri}}, request=True)["result"]
    symbol_time = time.time() - started
    before_answer = server.published(uri)
    expect("responding: the outline is answered while the check runs", len(symbols) > 2500 and before_answer == [],
           f"{len(symbols)} symbols, {len(before_answer)} diagnostics before the answer")
    expect("responding: and much sooner than a check takes", symbol_time < check_time / 2, f"{symbol_time:.2f} s against {check_time:.2f} s")
    print(f"    the outline takes {symbol_time:.2f} s")

    started = time.time()
    at = position_of(second, "(probed ", 0, 2)
    items = server.send("textDocument/completion", {"textDocument": {"uri": uri}, "position": at}, request=True)["result"]
    expect("responding: so is a completion", items is not None and server.published(uri) == [], "")

    # A hover needs the check's types. It is asked while the check runs, and
    # answered when the check ends, with the types of the new text.
    at = position_of(second, "(ignore probed)", 0, 9)
    h = server.send("textDocument/hover", {"textDocument": {"uri": uri}, "position": at}, request=True)["result"]
    value = h["contents"]["value"] if h else ""
    expect("responding: a hover waits for the check, and has the new text's type", "(: probed string)" in value, value[:300])
    after = server.next_diagnostics(uri)
    expect("responding: the check of the change is published", [d for d in after if d["severity"] == 1] == [], after[:2])

    # A hover asked before the pause is over starts the check at once.
    third = slow_text("2.5")
    server.change(uri, third, 3)
    h = server.send("textDocument/hover", {"textDocument": {"uri": uri}, "position": at}, request=True)["result"]
    value = h["contents"]["value"] if h else ""
    expect("responding: a hover of text not yet checked is of that text", "(: probed double)" in value, value[:300])
    server.diagnostics_after("textDocument/didClose", uri)


def fields(server, tmp):
    path = os.path.join(tmp, "fields.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(FIELDS)
    found = server.diagnostics_after("textDocument/didOpen", uri, FIELDS)
    errors = [d for d in found if d["severity"] == 1]
    expect("fields: the file checks", errors == [], json.dumps(errors, indent=1))

    def hover(needle, offset=1):
        at = position_of(FIELDS, needle, 0, offset)
        h = server.send("textDocument/hover", {"textDocument": {"uri": uri}, "position": at}, request=True)["result"]
        return h and h["contents"]["value"]

    h = hover("(.distance leg)", 2)
    expect(
        "fields hover: a record field's type, its declaration and its doc",
        h
        and "(: .distance double)" in h
        and "(: distance double)" in h
        and "How far it goes." in h
        and "A field of `Leg`" in h,
        h,
    )
    h = hover("(.y p)", 2)
    expect("fields hover: a struct's field", h and "(: .y int)" in h and "A field of `Pos`" in h, h)
    h = hover("leg) 10.0", 0)
    expect(
        "fields hover: a local of a record type shows the record",
        h and "(: leg Leg)" in h and "(: Leg (Record (: distance double) (: name string)))" in h and "A part of a trip." in h,
        h,
    )
    h = hover("p) (.y", 0)
    expect("fields hover: a local of a struct type shows the struct", h and "(: Pos (Struct" in h, h)
    server.diagnostics_after("textDocument/didClose", uri)


STARS = """(type (: Tally (Union tally)))

(impl (Collector Tally)
  (type %elem bool)
  (type %acc int)
  (type %out int)
  (defun (collector-init c) 0)
  (defun (collector-step c acc x) (if x (+ acc 1) acc))
  (defun (collector-finish c acc) acc))

(: Tally)
(def equals tally)

(defun (main)
  (def xs (list 1 2))
  (println (written {equals* (= x y) (:for x xs) (:for y xs)}))
  (println (written {listing (* m 2) : (m xs) (:when (> m 1))}))
  (println (written {listing half : (e xs) = (half (/ e 2)) ? (> half 0)}))
  (println (written {listing* (* a b) (:for a xs) (:for b xs)}))
  (println (written (loop* (:for a xs) (:for b xs) (:acc t (summing (* a b))) => t)))
  0)
"""


def stars(server, tmp):
    """The name in front of a `*`, which is no part of it."""
    path = os.path.join(tmp, "stars.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(STARS)
    found = server.diagnostics_after("textDocument/didOpen", uri, STARS)
    expect("stars: the file checks", [d for d in found if d["severity"] == 1] == [], found)

    def ask(method, needle, offset, **more):
        params = {"textDocument": {"uri": uri}, "position": position_of(STARS, needle, 0, offset), **more}
        return server.send(method, params, request=True)

    answer = ask("textDocument/rename", "equals* (", 2, newName="matches")
    edits = answer.get("result", {}).get("changes", {}).get(uri, [])
    expect("stars: a rename keeps the star",
           len(edits) == 2 and all(e["range"]["end"]["character"] - e["range"]["start"]["character"] == len("equals")
                                   for e in edits),
           answer)
    answer = ask("textDocument/rename", "(m xs)", 1, newName="each")
    edits = answer.get("result", {}).get("changes", {}).get(uri, [])
    expect("stars: a variable bound after a `:`", len(edits) == 3, answer)
    answer = ask("textDocument/rename", "(half (/", 1, newName="part")
    edits = answer.get("result", {}).get("changes", {}).get(uri, [])
    expect("stars: a variable bound by a sign", len(edits) == 3, answer)
    h = ask("textDocument/hover", "listing* ", 2)["result"]
    expect("stars: hover shows the collector", h and "listing" in h["contents"]["value"], h)
    server.diagnostics_after("textDocument/didClose", uri)


RENAMING = """(export area)

(:doc helper
  (summary "Twice the number.")
  (arg x "A number.")
  (returns "Twice x."))
(: helper (-> int int))
(defun (helper x) (* 2 x))

(: area (-> int int string))
(defun (area w h)
  (def product (* w h))
  (defun (twice s) (* 2 s))
  (let ((n (helper 3))
        (xs (list 1 2 3)))
    (println #"n is ${n}")
    (println '(n xs))
    (let ((count 10))
      (println count))
    (str (displayed (twice product)) (displayed (+ n (length xs))))))

(: greet (-> string (#:greeting string) string))
(defun (greet who #:greeting "hello") (str greeting ", " who))

(defun (main) (println (area 2 3)) (println (greet "x")) 0)
"""


def renaming(server, tmp):
    path = os.path.join(tmp, "renaming.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(RENAMING)
    found = server.diagnostics_after("textDocument/didOpen", uri, RENAMING)
    expect("rename: the file checks", [d for d in found if d["severity"] == 1] == [], found)

    def ask(method, needle, offset, new=None):
        params = {"textDocument": {"uri": uri}, "position": position_of(RENAMING, needle, 0, offset)}
        if new is not None:
            params["newName"] = new
        return server.send(method, params, request=True)

    def renamed(needle, offset, new):
        """The text with the rename applied, or the refusal's message."""
        answer = ask("textDocument/rename", needle, offset, new)
        if "error" in answer:
            return None, answer["error"]["message"]
        lines = RENAMING.split("\n")
        edits = answer["result"]["changes"].get(uri, [])
        for e in sorted(edits, key=lambda e: (-e["range"]["start"]["line"], -e["range"]["start"]["character"])):
            a, b = e["range"]["start"], e["range"]["end"]
            line = lines[a["line"]]
            lines[a["line"]] = line[: a["character"]] + e["newText"] + line[b["character"] :]
        return "\n".join(lines), None

    prepared = ask("textDocument/prepareRename", "((n (helper", 2)["result"]
    expect(
        "rename: prepareRename gives the name and where it is",
        prepared and prepared["placeholder"] == "n"
        and prepared["range"]["start"] == position_of(RENAMING, "((n (helper", 0, 2),
        prepared,
    )

    text, why = renamed("((n (helper", 2, "num")
    expect(
        "rename: a local, in an interpolation too, and not in quoted data",
        text is not None
        and "((num (helper 3))" in text
        and "${num}" in text
        and "'(n xs)" in text
        and "(+ num (length xs))" in text,
        why or text,
    )

    text, why = renamed("(def product", 5, "prod")
    expect("rename: a def in a body", text is not None and "(def prod (* w h))" in text and "(displayed (twice prod))" in text,
           why or text)

    text, why = renamed("(defun (helper x)", 8, "double")
    expect(
        "rename: a top-level defun the module does not export, its signature and doc too",
        text is not None
        and "(:doc double" in text
        and "(: double (-> int int))" in text
        and "(defun (double x)" in text
        and "((n (double 3))" in text,
        why or text,
    )

    text, why = renamed("(defun (helper x)", 15, "k")
    expect("rename: a parameter, and the (arg ...) of its function's doc",
           text is not None and '(arg k "A number.")' in text and "(defun (helper k) (* 2 k))" in text,
           why or text)

    text, why = renamed("(defun (area w", 8, "rect-area")
    expect(
        "rename: an exported defun, its export clause and uses too",
        text is not None
        and "(export rect-area)" in text
        and "(: rect-area (-> int int string))" in text
        and "(defun (rect-area w h)" in text
        and "(println (rect-area 2 3))" in text,
        why or text,
    )

    for label, needle, offset, new, wanted in [
        ("a binding the new name would take a use from", "((n (helper", 2, "xs", "'xs' is bound at"),
        ("a use of the new name the renamed binding would take", "((n (helper", 2, "count", "'count' is used at"),
        ("a name defined elsewhere", "(length xs)", 1, "len", "is defined in core.bjo"),
        ("a keyword parameter", "(str greeting", 5, "hi", "keyword parameter"),
        ("main", "(defun (main)", 8, "start", "entry point"),
        ("a name of a definition the module sees", "(defun (helper x)", 8, "length", "is already defined"),
        ("a name that is not one", "((n (helper", 2, "two words", "is not a name"),
        ("a rename the check refuses", "(defun (twice s)", 8, "when", "would give the program an error"),
    ]:
        text, why = renamed(needle, offset, new)
        expect(f"rename refused: {label}", text is None and why and wanted in why, why or text)

    # The renamed text is what the editor ends up with, and it checks.
    text, _ = renamed("((n (helper", 2, "num")
    server.change(uri, text, 2)
    found = server.next_diagnostics(uri)
    expect("rename: the renamed text checks", [d for d in found if d["severity"] == 1] == [], found)
    server.diagnostics_after("textDocument/didClose", uri)


SHAPES = """(type (: Shape (Union (: Circle int) (: Square int))))

(: size (-> Shape int))
(defun (size s)
  (match s
    ((Circle r) r)
    ((Square w) w)))

(defun (main) (println (int->string (size (Circle 2)))) 0)
"""


def referencing(server, tmp):
    path = os.path.join(tmp, "renaming.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(RENAMING)
    server.diagnostics_after("textDocument/didOpen", uri, RENAMING)

    def ask(method, text, file_uri, needle, offset, nth=0, definition=True):
        params = {"textDocument": {"uri": file_uri}, "position": position_of(text, needle, nth, offset)}
        if method == "textDocument/references":
            params["context"] = {"includeDeclaration": definition}
        return server.send(method, params, request=True)["result"]

    def at(text, found):
        """Each location as the line it is on and what it covers."""
        lines = text.split("\n")
        return sorted(
            (l["range"]["start"]["line"],
             lines[l["range"]["start"]["line"]][l["range"]["start"]["character"]:l["range"]["end"]["character"]])
            for l in found or [])

    def lines(text, *needles):
        return sorted(line_of(text, n) for n in needles)

    found = ask("textDocument/references", RENAMING, uri, "(+ n", 3)
    expect("references: a local's binding and uses, in an interpolation too, not in quoted data",
           [l for l, _ in at(RENAMING, found)] == lines(RENAMING, "((n (helper", "${n}", "(+ n")
           and all(name == "n" for _, name in at(RENAMING, found)),
           at(RENAMING, found))

    found = ask("textDocument/references", RENAMING, uri, "(+ n", 3, definition=False)
    expect("references: without the declaration, a local's uses only",
           [l for l, _ in at(RENAMING, found)] == lines(RENAMING, "${n}", "(+ n"), at(RENAMING, found))

    found = ask("textDocument/references", RENAMING, uri, "(helper 3)", 1)
    expect("references: a top-level defun, in its doc and signature too",
           [l for l, _ in at(RENAMING, found)]
           == lines(RENAMING, "(:doc helper", "(: helper", "(defun (helper", "(helper 3)"),
           at(RENAMING, found))

    found = ask("textDocument/references", RENAMING, uri, "(defun (area", 8)
    expect("references: an exported name, in this module",
           [l for l, _ in at(RENAMING, found)]
           == lines(RENAMING, "(export area)", "(: area", "(defun (area", "(println (area"),
           at(RENAMING, found))

    found = ask("textDocument/references", RENAMING, uri, "(length xs)", 1)
    expect("references: an imported name, where this module uses it",
           at(RENAMING, found) == [(line_of(RENAMING, "(length xs)"), "length")], at(RENAMING, found))

    found = ask("textDocument/references", RENAMING, uri, "(str greeting", 5)
    expect("references: a keyword parameter, in its function",
           [l for l, _ in at(RENAMING, found)] == lines(RENAMING, "#:greeting \"hello\"", "(str greeting"),
           at(RENAMING, found))

    found = ask("textDocument/documentHighlight", RENAMING, uri, "(+ n", 3)
    kinds = sorted((h["range"]["start"]["line"], h["kind"]) for h in found or [])
    expect("highlight: the binding as a write, the uses as reads",
           kinds == sorted([(line_of(RENAMING, "((n (helper"), 3), (line_of(RENAMING, "${n}"), 2),
                            (line_of(RENAMING, "(+ n"), 2)]),
           kinds)
    server.diagnostics_after("textDocument/didClose", uri)

    path = os.path.join(tmp, "shapes.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(SHAPES)
    server.diagnostics_after("textDocument/didOpen", uri, SHAPES)

    found = ask("textDocument/references", SHAPES, uri, "(-> Shape", 4)
    expect("references: a type, its declaration and the signature that names it",
           at(SHAPES, found) == sorted([(0, "Shape"), (line_of(SHAPES, "(-> Shape"), "Shape")]), at(SHAPES, found))

    found = ask("textDocument/references", SHAPES, uri, "(Circle 2)", 1)
    expect("references: a constructor, its case, a pattern and a use",
           at(SHAPES, found)
           == sorted([(0, "Circle"), (line_of(SHAPES, "((Circle r)"), "Circle"), (line_of(SHAPES, "(Circle 2)"), "Circle")]),
           at(SHAPES, found))
    server.diagnostics_after("textDocument/didClose", uri)


INCOMPLETE = """(type (: Shape (Union (: Circle int) (: Square int) Empty)))

(: size (-> Shape int))
(defun (size s)
  (match s
    ((Circle r) r)))

(: pick (-> (Option Shape) int))
(defun (pick o)
  (match o
    ((Some (Circle r)) r)
    (None 0)))

(defun (main) (println (int->string (+ (size Empty) (pick None)))) 0)
"""

HOLES = """(type (: Shape (Union (: Circle int) (: Square int) Empty)))

(: add-size (-> Shape int int))
(defun (add-size s n) n)

(: total-size (-> (List Shape) int))
(defun (total-size shapes)
  (list-foldl _ 0 shapes))

(: default-shape (-> Shape))
(defun (default-shape) _)

(defun (main) (println (int->string (total-size (list (default-shape))))) 0)
"""

EMPTY_MATCH = """(type (: Shape (Union (: Circle int) (: Square int) Empty)))

(: size (-> Shape int))
(defun (size s)
  (match s))

(: pick (-> (Option Shape) int))
(defun (pick o)
  (match o
    (x #:when (some? x) 1)))

(defun (main) (println (int->string (+ (size Empty) (pick None)))) 0)
"""


def applied(text, edits):
    """`text` with LSP text edits made, the last first."""
    lines = text.split("\n")
    offsets = [0]
    for line in lines:
        offsets.append(offsets[-1] + len(line) + 1)

    def offset(p):
        return offsets[p["line"]] + p["character"]

    for e in sorted(edits, key=lambda e: -offset(e["range"]["start"])):
        a, b = offset(e["range"]["start"]), offset(e["range"]["end"])
        text = text[:a] + e["newText"] + text[b:]
    return text


UNSIGNED = """(import (std prelude))

(defun (double n)
  (* n 2))

(defun (label n #:prefix "n = ")
  (str prefix (int->string n)))

(defun (pick first #:rest others)
  (if (> (array-length others) 0) (array-ref others 0) first))

  (defun (shout text)
    (string-upcase text))

(defun (broken n)
  (string-length n 1 2 3))

(defun (main)
  (println (int->string (double 2)))
  0)
"""


def acting(server, tmp):
    def open_(name, text):
        path = os.path.join(tmp, name)
        uri = "file://" + path
        with open(path, "w") as f:
            f.write(text)
        return uri, server.diagnostics_after("textDocument/didOpen", uri, text)

    def actions(uri, text, needle, offset=1):
        at = position_of(text, needle, 0, offset)
        params = {"textDocument": {"uri": uri}, "range": {"start": at, "end": at}, "context": {"diagnostics": []}}
        return server.send("textDocument/codeAction", params, request=True)["result"] or []

    def edit_of(found, title, uri):
        chosen = [a for a in found if a["title"] == title]
        return chosen[0]["edit"]["changes"][uri] if chosen else None

    uri, found = open_("incomplete.bjo", INCOMPLETE)
    expect("actions: the incomplete matches are reported",
           len([d for d in found if "does not cover every value" in d["message"]]) == 2, found)

    found = actions(uri, INCOMPLETE, "(match s", 1)
    first = edit_of(found, "Add the 2 missing clauses", uri)
    expect("actions: a match lacking two cases is offered both", first is not None, [a["title"] for a in found])
    fixed = applied(INCOMPLETE, first or [])
    expect("actions: the clauses go after the last one, lined up with it",
           "    ((Circle r) r)\n    ((Square _) _)\n    (Empty _))" in fixed, fixed)

    # Both actions are of the text as checked, so both go into it together.
    found = actions(uri, INCOMPLETE, "(match o", 1)
    second = edit_of(found, "Add the 2 missing clauses", uri)
    fixed = applied(INCOMPLETE, (first or []) + (second or []))
    expect("actions: a nested case is spelled out",
           "    (None 0)\n    ((Some (Square _)) _)\n    ((Some Empty) _))" in fixed, fixed)

    server.change(uri, fixed, 2)
    after = server.next_diagnostics(uri)
    expect("actions: with the clauses added, every match covers its type and the bodies are holes",
           not any("does not cover" in d["message"] for d in after)
           and len([d for d in after if d["message"].startswith("Hole at")]) == 4,
           [d["message"].splitlines()[0] for d in after])
    server.diagnostics_after("textDocument/didClose", uri)

    uri, found = open_("holes.bjo", HOLES)
    found = actions(uri, HOLES, "(list-foldl _", 12)
    titles = [a["title"] for a in found]
    expect("actions: a hole is offered the binding that fits it, and a fun",
           "Fill with add-size" in titles and "Fill with (fun (x y) _)" in titles, titles)
    filled = applied(HOLES, edit_of(found, "Fill with add-size", uri) or [])
    expect("actions: filling replaces the hole", "(list-foldl add-size 0 shapes)" in filled, filled)

    found = actions(uri, HOLES, "(defun (default-shape) _", 23)
    titles = [a["title"] for a in found]
    expect("actions: a hole of a union's type is offered its cases, each once",
           sorted(titles) == ["Fill with (Circle _)", "Fill with (Square _)", "Fill with Empty"], titles)

    expect("actions: nothing is offered away from a hole", actions(uri, HOLES, "(defun (add-size", 8) == [],
           actions(uri, HOLES, "(defun (add-size", 8))

    # A match with no clauses yet lacks every case, each its own clause, not
    # one `_`; so does one whose clauses all have a guard.
    uri, found = open_("empty-match.bjo", EMPTY_MATCH)
    found = actions(uri, EMPTY_MATCH, "(match s", 1)
    empty = edit_of(found, "Add the 3 missing clauses", uri)
    expect("actions: a match with no clauses is offered every case",
           empty is not None, [a["title"] for a in found])
    fixed = applied(EMPTY_MATCH, empty or [])
    expect("actions: each case a clause, under the match",
           "  (match s\n    ((Circle _) _)\n    ((Square _) _)\n    (Empty _)))" in fixed, fixed)
    found = actions(uri, EMPTY_MATCH, "(match o", 1)
    guarded = edit_of(found, "Add the 2 missing clauses", uri)
    fixed = applied(EMPTY_MATCH, guarded or [])
    expect("actions: clauses that all have a guard cover nothing, so every case is offered",
           "    (x #:when (some? x) 1)\n    (None _)\n    ((Some _) _)))" in fixed, fixed)
    server.diagnostics_after("textDocument/didClose", uri)

    # A function with no signature is offered the one its body gives it. It
    # is valid without one, since none of them is exported, so the only error
    # is the body of `broken`.
    def errors(diagnostics):
        return [d["message"].splitlines()[0] for d in diagnostics if "Error at" in d["message"]]

    uri, found = open_("unsigned.bjo", UNSIGNED)
    expect("actions: a function with no signature that is not exported is valid",
           len(errors(found)) == 1 and "'string-length' takes 1 argument" in errors(found)[0],
           [d["message"] for d in found])

    def signature_of(needle):
        found = actions(uri, UNSIGNED, needle, 1)
        titles = [a["title"] for a in found if a["title"].startswith("Write the signature ")]
        return titles[0][len("Write the signature "):] if titles else None, found

    written, found = signature_of("(defun (double")
    # `(* n 2)`: an int of any unit. The variable is one that inference
    # made, and it is written as `%a`.
    expect("actions: a signature with a variable that inference made", written == "(: (-> (int %a) (int %a)))", written)
    fixed = applied(UNSIGNED, edit_of(found, "Write the signature " + (written or ""), uri) or [])
    expect("actions: the signature goes on a line above the definition",
           "\n(: (-> (int %a) (int %a)))\n(defun (double n)\n" in fixed, fixed)
    written, _ = signature_of("(defun (label")
    expect("actions: a keyword parameter in a signature", written == "(: (-> int (#:prefix string) string))", written)
    written, _ = signature_of("(defun (pick")
    expect("actions: a rest parameter in a signature", written == "(: (-> %a #:rest %a %a))", written)
    written, found = signature_of("(defun (shout")
    fixed = applied(UNSIGNED, edit_of(found, "Write the signature " + (written or ""), uri) or [])
    expect("actions: an indented definition gets its signature at its column",
           "\n  (: (-> string string))\n  (defun (shout text)\n" in fixed, fixed)
    written, _ = signature_of("(defun (broken")
    expect("actions: a body that does not check gives no signature", written is None, written)
    _, found = signature_of("(* n 2)")
    expect("actions: the signature is not offered in the body", found == [], found)

    # With the signatures written, the file has only the error it had.
    fixed = UNSIGNED
    edits = []
    for needle in ["(defun (double", "(defun (label", "(defun (pick", "(defun (shout"]:
        written, found = signature_of(needle)
        edits += edit_of(found, "Write the signature " + (written or ""), uri) or []
    fixed = applied(UNSIGNED, edits)
    server.change(uri, fixed, 2)
    after = server.next_diagnostics(uri)
    expect("actions: with the signatures written, those functions check",
           len(errors(after)) == 1 and "'string-length' takes 1 argument" in errors(after)[0],
           [d["message"].splitlines()[0] for d in after])
    server.diagnostics_after("textDocument/didClose", uri)


# What a client is told of an action: the errors it is for, whether it is the
# one to apply without asking, and the kinds of action it asks for.
DEFINER = """(export defadder)
(import (std syntax-match))

(def/macro (defadder form inject compare)
  (syntax-match form
    ((_ name n) #'(defun (,name x) (+ x ,n)))))
"""

DEFINED = """(import (std prelude))
(import "definer.bjo")

(defadder add-two 2)

(defun (twice n) (* 2 n))

(: (-> int int))
(defun (signed n) n)

(defun (thrice n)
  (string-append "a" (int->string (* 3 n))))
"""

ONE_LACKING = """(import (std prelude))

(defun (twice n) (* 2 n))
"""

UNBOUND = """(import (std prelude))

(def/mutable seen (hashset-empty))

(: main (-> (IArray string) int))
(defun (main args)
  (sort-of-thing seen))
"""

EXPORTING = """(import (std prelude))
(export label name)

(defun (label x) (string-append "a" x))

(defun (name x) (string-length x))
"""


def kinds_of_action(server, tmp):
    def open_(name, text):
        path = os.path.join(tmp, name)
        uri = "file://" + path
        with open(path, "w") as f:
            f.write(text)
        return uri, server.diagnostics_after("textDocument/didOpen", uri, text)

    def actions(uri, text, needle, offset=1, diagnostics=(), only=None):
        at = position_of(text, needle, 0, offset)
        context = {"diagnostics": list(diagnostics)}
        if only is not None:
            context["only"] = only
        params = {"textDocument": {"uri": uri}, "range": {"start": at, "end": at}, "context": context}
        return server.send("textDocument/codeAction", params, request=True)["result"] or []

    def titles(found):
        return [a["title"] for a in found]

    # The diagnostics an action is for, and whether it is preferred.
    uri, found = open_("two-matches.bjo", INCOMPLETE)
    for needle in ["(match s", "(match o"]:
        start = position_of(INCOMPLETE, needle, 0, 0)
        clauses = actions(uri, INCOMPLETE, needle, 1, found)
        expect(f"action kinds: the clauses {needle} lacks are for its error alone, and preferred",
               [[d["range"]["start"] for d in a.get("diagnostics", [])] for a in clauses] == [[start]]
               and all(a["diagnostics"][0] in found and a.get("isPreferred") for a in clauses), clauses)
    clauses = actions(uri, INCOMPLETE, "(match s", 1)
    expect("action kinds: an action names no diagnostic that the client did not send",
           clauses != [] and all("diagnostics" not in a for a in clauses), clauses)
    server.diagnostics_after("textDocument/didClose", uri)

    uri, found = open_("unbound.bjo", UNBOUND)
    expect("action kinds: both unbound names are reported", len(found) == 2, found)
    imports = actions(uri, UNBOUND, "(hashset-empty", 2, found)
    expect("action kinds: an import is for the error that names what it imports",
           imports != [] and all([d["message"] for d in a.get("diagnostics", [])] == ["Unbound variable: hashset-empty"]
                                 for a in imports), imports)
    expect("action kinds: the import of the only module is preferred, that of the name alone is not",
           [(a["title"], a.get("isPreferred", False)) for a in imports]
           == [("Import (std hashset)", True), ("Import hashset-empty from (std hashset)", False)], imports)
    server.diagnostics_after("textDocument/didClose", uri)

    uri, found = open_("filling.bjo", HOLES)
    fills = actions(uri, HOLES, "(list-foldl _", 12, found)
    expect("action kinds: what fills a hole is for the hole's error, and none is preferred",
           fills != [] and all([d["message"][:7] for d in a.get("diagnostics", [])] == ["Hole at"]
                               and "isPreferred" not in a for a in fills), fills)

    # The kinds a client asks for.
    expect("action kinds: asked for quick fixes, those are returned",
           actions(uri, HOLES, "(list-foldl _", 12, only=["quickfix"]) == actions(uri, HOLES, "(list-foldl _", 12))
    expect("action kinds: asked for refactorings, no quick fix is returned",
           actions(uri, HOLES, "(list-foldl _", 12, only=["refactor"]) == [])
    server.diagnostics_after("textDocument/didClose", uri)

    # Every missing signature at once.
    with open(os.path.join(tmp, "definer.bjo"), "w") as f:
        f.write(DEFINER)
    uri, _ = open_("defined.bjo", DEFINED)
    every = "Write the 2 missing signatures"
    found = actions(uri, DEFINED, "(defun (twice", 1)
    expect("action kinds: at a function without a signature, all of them are offered too",
           [a["kind"] for a in found if a["title"] == every] == ["source.addMissingSignatures"] and len(found) == 2,
           titles(found))
    expect("action kinds: no signature is offered above a macro call",
           actions(uri, DEFINED, "(defadder", 1) == [], actions(uri, DEFINED, "(defadder", 1))
    for only in ["source", "source.addMissingSignatures"]:
        found = actions(uri, DEFINED, "(import (std", 1, only=[only])
        expect(f"action kinds: asked for {only}, all signatures are offered anywhere", titles(found) == [every], found)
    expect("action kinds: asked for another source action, none is",
           actions(uri, DEFINED, "(defun (twice", 1, only=["source.organizeImports"]) == [])
    fixed = applied(DEFINED, found[0]["edit"]["changes"][uri] if found else [])
    expect("action kinds: each signature goes above its definition",
           "\n(: (-> (int %a) (int %a)))\n(defun (twice n)" in fixed
           and "\n(: (-> int string))\n(defun (thrice n)" in fixed and fixed.count("(: (->") == 3, fixed)
    server.change(uri, fixed, 2)
    after = server.next_diagnostics(uri)
    expect("action kinds: with them written, the file checks",
           not any(d["severity"] == 1 for d in after), after)
    expect("action kinds: and none is missing",
           actions(uri, fixed, "(import (std", 1, only=["source"]) == [])
    server.diagnostics_after("textDocument/didClose", uri)

    uri, _ = open_("one-lacking.bjo", ONE_LACKING)
    found = titles(actions(uri, ONE_LACKING, "(defun (twice", 1))
    expect("action kinds: one missing signature is offered once", len(found) == 1, found)
    found = titles(actions(uri, ONE_LACKING, "(import", 1, only=["source"]))
    expect("action kinds: asked for source actions, it is offered anywhere", found == ["Write the missing signature"], found)
    server.diagnostics_after("textDocument/didClose", uri)

    # An exported function without a signature, which is an error.
    uri, found = open_("exporting.bjo", EXPORTING)
    messages = [d["message"] for d in found]
    expect("action kinds: each export without a signature is an error",
           len(found) == 2 and all("has no type signature" in m for m in messages), found)
    shown = server.send("textDocument/hover", {"textDocument": {"uri": uri},
                                               "position": position_of(EXPORTING, "(string-length x)", 0, 15)},
                        request=True)["result"]
    expect("action kinds: the types in such a file are known", "string" in json.dumps(shown), shown)
    at_export = actions(uri, EXPORTING, "(export", 1, found)
    expect("action kinds: at that error, the signature of each is offered, and all of them",
           titles(at_export) == ["Write the signature of label, (: (-> string string))",
                                 "Write the signature of name, (: (-> string int))",
                                 "Write the 2 missing signatures"], at_export)
    expect("action kinds: each names the error it is for",
           [[d["message"] for d in a.get("diagnostics", [])] for a in at_export]
           == [messages[:1], messages[1:], messages], at_export)
    expect("action kinds: at its definition, the signature is offered too",
           titles(actions(uri, EXPORTING, "(defun (name", 1))
           == ["Write the signature (: (-> string int))", "Write the 2 missing signatures"])
    fixed = applied(EXPORTING, at_export[-1]["edit"]["changes"][uri] if at_export else [])
    server.change(uri, fixed, 2)
    after = server.next_diagnostics(uri)
    expect("action kinds: with the exported signatures written, the file checks", after == [], after)
    server.diagnostics_after("textDocument/didClose", uri)


CHAIN_MACROS = """;; Two macros, one expanding to the other.
(import (std syntax-match))

(def/macro (twice form inject compare)
  (syntax-match form
    ((_ e) #'(both ,e ,e))))

(def/macro (both form inject compare)
  (syntax-match form
    ((_ a b) #'(let ((tmp ,a)) (+ tmp ,b)))))
"""

CHAIN = """(import "chain-macros.bjo")

(: main (-> (IArray string) int))
(defun (main args)
  (twice 21))
"""


def expanding(server, tmp):
    with open(os.path.join(tmp, "chain-macros.bjo"), "w") as f:
        f.write(CHAIN_MACROS)
    path = os.path.join(tmp, "chain.bjo")
    uri = "file://" + path
    with open(path, "w") as f:
        f.write(CHAIN)
    found = server.diagnostics_after("textDocument/didOpen", uri, CHAIN)
    expect("expansion: a file with an imported macro module checks", found == [], found)
    expect(
        "expansion: the import was built by the installed compiler",
        os.path.exists(os.path.join(tmp, "chain-macros.dll")),
        os.listdir(tmp),
    )

    def expand(needle, **flags):
        at = position_of(CHAIN, needle, 0, 2)
        answer = server.send(
            "bjolang/expandMacro", dict(textDocument={"uri": uri}, position=at, **flags), request=True
        )
        return answer["result"]

    r = expand("(twice", full=False)
    expect("expansion: one step", r and r["macro"] == "twice" and r["text"] == "(both 21 21)", r)
    r = expand("(twice")
    expect("expansion: all the way", r and r["text"] == "(let ((tmp 21)) (+ tmp 21))", r)
    r = expand("(twice", hygienic=True)
    expect("expansion: hygienic names kept", r and "tmp__" in r["text"], r)
    r = expand("(defun (main", full=False)
    expect("expansion: none where there is no macro call", r is None, r)

    # An unsaved change is expanded as it stands, without waiting for the pause.
    changed = CHAIN.replace("(twice 21)", "(twice (twice 1))")
    server.change(uri, changed, 2)
    at = position_of(changed, "(twice (twice", 0, 2)
    r = server.send("bjolang/expandMacro", {"textDocument": {"uri": uri}, "position": at}, request=True)["result"]
    expect(
        "expansion: of the buffer, nested calls expanded too",
        r and r["text"].count("(+ tmp") == 3 and "twice" not in r["text"] and "both" not in r["text"],
        r,
    )
    server.diagnostics_after("textDocument/didClose", uri)


GREET = """(import (std prelude))

(export greet)

;; Says hello.
(: greet (-> string string))
(defun (greet name) (string-append "hello, " name))
"""

USES_GREET = """(import (std prelude))
(import (mylib greet))

(: main (-> (IArray string) int))
(defun (main args)
  (println (greet "you"))
  0)
"""


def packages():
    """A project's packages, as `bjo` wrote them into its `.bjo/roots`. Each
    case has a server of its own, as one serves the project of the first file
    it is asked about."""

    def started():
        server = Server()
        server.send("initialize", {"processId": None, "rootUri": None, "capabilities": {}}, request=True)
        server.send("initialized")
        return server

    def stopped(server):
        server.send("shutdown", request=True)
        server.send("exit")
        server.proc.wait(timeout=10)

    with tempfile.TemporaryDirectory() as tmp:
        lib = os.path.join(tmp, "mylib", "src")
        project = os.path.join(tmp, "app")
        os.makedirs(lib)
        os.makedirs(os.path.join(project, "src"))
        os.makedirs(os.path.join(project, ".bjo"))
        with open(os.path.join(lib, "greet.bjo"), "w") as f:
            f.write(GREET)
        with open(os.path.join(project, "manifest.bjodat"), "w") as f:
            f.write('(package (name (app)) (version "0.1.0"))\n')
        with open(os.path.join(project, ".bjo", "roots"), "w") as f:
            f.write(f'(roots (root (mylib) "{lib}"))\n')
        path = os.path.join(project, "src", "main.bjo")
        uri = "file://" + path
        with open(path, "w") as f:
            f.write(USES_GREET)

        server = started()
        found = server.diagnostics_after("textDocument/didOpen", uri, USES_GREET)
        expect("packages: an import from the project's packages checks", found == [], json.dumps(found, indent=1))

        at = position_of(USES_GREET, '(greet "you")')
        d = server.send(
            "textDocument/definition", {"textDocument": {"uri": uri}, "position": at}, request=True
        )["result"]
        expect(
            "packages: go to definition reaches the package",
            d and d["uri"] == "file://" + os.path.join(lib, "greet.bjo"),
            d,
        )
        items = server.send(
            "textDocument/completion",
            {"textDocument": {"uri": uri}, "position": position_of(USES_GREET, '(greet "you")', 0, 4)},
            request=True,
        )["result"]["items"]
        expect("packages: completion offers the package's names", any(i["label"] == "greet" for i in items))
        ext_rename = server.send(
            "textDocument/rename",
            {"textDocument": {"uri": uri}, "position": at, "newName": "welcome"},
            request=True,
        )
        expect(
            "packages: rename refused for symbol defined outside workspace",
            "error" in ext_rename and "outside this workspace" in ext_rename["error"]["message"],
            ext_rename,
        )
        stopped(server)

        # The same project before `bjo fetch`: the server says what to do.
        os.remove(os.path.join(project, ".bjo", "roots"))
        server = started()
        found = server.diagnostics_after("textDocument/didOpen", uri, USES_GREET)
        expect(
            "packages: unfetched, a warning says to run bjo fetch",
            any(d["severity"] == 2 and "bjo fetch" in d["message"] for d in found),
            json.dumps(found, indent=1),
        )
        stopped(server)


with tempfile.TemporaryDirectory() as tmp:
    path = os.path.join(tmp, "smoke.bjo")
    uri = "file://" + path
    server = Server()

    answer = server.send("initialize", {"processId": None, "rootUri": None, "capabilities": {}}, request=True)
    expect("initialize answers capabilities", "capabilities" in answer.get("result", {}), answer)
    server.send("initialized")

    with open(path, "w") as f:
        f.write(BROKEN)
    found = server.diagnostics_after("textDocument/didOpen", uri, BROKEN)
    expect("a type error is reported", len(found) >= 1 and found[0]["severity"] == 1, found)
    expect(
        "on the line it is on",
        any(d["range"]["start"]["line"] == 4 for d in found),
        json.dumps(found, indent=1),
    )
    # `(+ 1 "two")`: the compiler says the column of the `1`, and the form
    # there is what is marked.
    expect(
        "at its column, marking the form there",
        any(
            d["range"]["start"] == {"line": 4, "character": 5}
            and d["range"]["end"] == {"line": 4, "character": 6}
            for d in found
        ),
        json.dumps(found, indent=1),
    )
    for d in found:
        print("   ", d["range"]["start"], d["message"].splitlines()[0])

    # Saved: the editor sends the change, writes the file, and says so.
    server.change(uri, FIXED, 2)
    with open(path, "w") as f:
        f.write(FIXED)
    found = server.diagnostics_after("textDocument/didSave", uri)
    expect("the fixed file has none", found == [], json.dumps(found, indent=1))

    # Not saved: the check follows the buffer once typing pauses, while the
    # file on disk stays fixed.
    server.change(uri, UNCLOSED, 3)
    found = server.next_diagnostics(uri)
    expect("a parse error in an unsaved buffer is reported", len(found) >= 1, found)
    for d in found:
        print("   ", d["range"]["start"], d["message"].splitlines()[0])

    # A burst of typing is checked once, after it, not once per change.
    for version in range(4, 9):
        server.change(uri, FIXED if version % 2 else BROKEN, version)
    found = server.next_diagnostics(uri)
    expect("a burst is checked as its last text", len(found) >= 1, found)
    import time
    time.sleep(1.0)
    server.send("textDocument/documentSymbol", {"textDocument": {"uri": uri}}, request=True)
    expect("and only once", server.published(uri) == [], "more than one check published")

    found = server.diagnostics_after("textDocument/didClose", uri)
    expect("closing clears them", found == [], found)

    if wanted("symbols_and_definitions"):
        symbols_and_definitions(server, tmp)
    if wanted("documented"):
        documented(server, tmp)
    if wanted("constrained"):
        constrained(server, tmp)
    if wanted("completing"):
        completing(server, tmp)
    if wanted("importing"):
        importing(server, tmp)
    if wanted("adding_imports"):
        adding_imports(server, tmp)
    if wanted("locals_"):
        locals_(server, tmp)
    if wanted("binders_"):
        binders_(server, tmp)
    if wanted("declarations"):
        declarations(server, tmp)
    if wanted("inferred"):
        inferred(server, tmp)
    if wanted("fields"):
        fields(server, tmp)
    if wanted("ranges"):
        ranges(server, tmp)
    if wanted("helping"):
        helping(server, tmp)
    if wanted("formatting"):
        formatting(server, tmp)
    if wanted("responding"):
        responding(server, tmp)
    if wanted("renaming"):
        renaming(server, tmp)
        stars(server, tmp)
    if wanted("referencing"):
        referencing(server, tmp)
    if wanted("acting"):
        acting(server, tmp)
    if wanted("kinds_of_action"):
        kinds_of_action(server, tmp)
    if wanted("expanding"):
        expanding(server, tmp)

    answer = server.send("shutdown", request=True)
    expect("shutdown answers", "result" in answer, answer)
    server.send("exit")
    expect("exit ends the process with 0", server.proc.wait(timeout=10) == 0)

def renaming_exported():
    """Cross-module renaming of exported functions across a workspace."""

    def apply_changes(texts, changes):
        out = dict(texts)
        for uri, edits in changes.items():
            lines = out[uri].split("\n")
            for e in sorted(edits, key=lambda e: (-e["range"]["start"]["line"], -e["range"]["start"]["character"])):
                a, b = e["range"]["start"], e["range"]["end"]
                line = lines[a["line"]]
                lines[a["line"]] = line[: a["character"]] + e["newText"] + line[b["character"] :]
            out[uri] = "\n".join(lines)
        return out

    with tempfile.TemporaryDirectory() as tmp:
        src = os.path.join(tmp, "src")
        os.makedirs(src)
        os.makedirs(os.path.join(tmp, ".bjo"))
        with open(os.path.join(tmp, "manifest.bjodat"), "w") as f:
            f.write('(package (name (app)) (version "0.1.0"))\n')
        with open(os.path.join(tmp, ".bjo", "roots"), "w") as f:
            f.write(f'(roots (root (app) "{src}"))\n')

        files = {
            "greet.bjo": """(import (std prelude))
(export greet other)

(:doc greet
  (summary "Says hello.")
  (arg name "Who to greet.")
  (returns "A greeting."))
(: greet (-> string string))
(defun (greet name) (string-append "hello, " name))

(: other (-> string string))
(defun (other name) name)
""",
            "other_greet.bjo": """(import (std prelude))
(export greet)

(: greet (-> string string))
(defun (greet name) (string-append "hi, " name))
""",
            "shadow_import.bjo": """(import (std prelude))
(import (app greet))
(import (app other_greet))

(: use-later (-> string string))
(defun (use-later s) (greet s))
""",
            "plain.bjo": """(import (std prelude))
(import (app greet))

(: taken (-> string string))
(defun (taken x) x)

(: use-plain (-> string string))
(defun (use-plain s)
  (let ((clash "x"))
    (string-append (greet clash) (taken s))))
""",
            "only_hit.bjo": """(import (std prelude))
(import (only (app greet) greet))

(: use-only (-> string string))
(defun (use-only s) (greet s))
""",
            "only_miss.bjo": """(import (std prelude))
(import (only (app greet) other))

(: greet (-> string string))
(defun (greet s) (other s))
""",
            "exc.bjo": """(import (std prelude))
(import (except (app greet) greet))

(: greet (-> string string))
(defun (greet s) (other s))
""",
            "ren.bjo": """(import (std prelude))
(import (rename (app greet) (greet say-hi)))

(: use-ren (-> string string))
(defun (use-ren s) (say-hi s))
""",
            "pref.bjo": """(import (std prelude))
(import (prefix (app greet) "g-"))

(: use-pref (-> string string))
(defun (use-pref s) (g-greet s))
""",
            "post.bjo": """(import (std prelude))
(import (postfix (only (app greet) greet) "-fn"))

(: use-post (-> string string))
(defun (use-post s) (greet-fn s))
""",
            "shadow.bjo": """(import (std prelude))
(import (app greet))

(: greet (-> string string))
(defun (greet s) s)

(: use-shadow (-> string string))
(defun (use-shadow s) (greet s))
""",
            "facade.bjo": """(import (std prelude))
(import (app greet))
(re-export greet)
""",
            "facade_all.bjo": """(import (std prelude))
(import (app greet))
(re-export (everything-from (app greet)))
""",
            "consumer.bjo": """(import (std prelude))
(import (app facade))

(: use-consumer (-> string string))
(defun (use-consumer s) (greet s))
""",
            "consumer_all.bjo": """(import (std prelude))
(import (app facade_all))

(: use-consumer-all (-> string string))
(defun (use-consumer-all s) (greet s))
""",
            "rel.bjo": """(import (std prelude))
(import "greet.bjo")

(: use-rel (-> string string))
(defun (use-rel s) (greet s))
""",
        }

        uris = {}
        texts_by_uri = {}
        for name, content in files.items():
            p = os.path.join(src, name)
            with open(p, "w") as f:
                f.write(content)
            u = "file://" + p
            uris[name] = u
            texts_by_uri[u] = content

        server = Server()
        server.send(
            "initialize",
            {"processId": None, "rootUri": "file://" + tmp, "capabilities": {}},
            request=True,
        )
        server.send("initialized")

        found = server.diagnostics_after("textDocument/didOpen", uris["greet.bjo"], files["greet.bjo"])
        expect("exported rename: defining file checks", [d for d in found if d["severity"] == 1] == [], found)

        # 1. Rename from defining module across all importers, modifiers, re-exports, and relative imports.
        ans = server.send(
            "textDocument/rename",
            {
                "textDocument": {"uri": uris["greet.bjo"]},
                "position": position_of(files["greet.bjo"], "(defun (greet name)", 0, 8),
                "newName": "welcome",
            },
            request=True,
        )
        expect("exported rename: succeeds from defining module", "result" in ans, ans)
        changes = ans["result"]["changes"]
        after = apply_changes(texts_by_uri, changes)

        expect(
            "exported rename: updates defining file (export, doc, sig, defun)",
            "(export welcome other)" in after[uris["greet.bjo"]]
            and "(:doc welcome" in after[uris["greet.bjo"]]
            and "(: welcome (-> string string))" in after[uris["greet.bjo"]]
            and "(defun (welcome name)" in after[uris["greet.bjo"]],
            after[uris["greet.bjo"]],
        )
        expect(
            "exported rename: updates plain importer without corrupting module path",
            "(import (app greet))" in after[uris["plain.bjo"]]
            and "(welcome clash)" in after[uris["plain.bjo"]],
            after[uris["plain.bjo"]],
        )
        expect(
            "exported rename: updates (only ...) clause and body",
            "(import (only (app greet) welcome))" in after[uris["only_hit.bjo"]]
            and "(welcome s)" in after[uris["only_hit.bjo"]],
            after[uris["only_hit.bjo"]],
        )
        expect(
            "exported rename: skips importer whose (only ...) omits the symbol",
            uris["only_miss.bjo"] not in changes,
            changes.get(uris["only_miss.bjo"]),
        )
        expect(
            "exported rename: updates (except ...) clause only, leaves own def untouched",
            "(import (except (app greet) welcome))" in after[uris["exc.bjo"]]
            and "(defun (greet s)" in after[uris["exc.bjo"]],
            after[uris["exc.bjo"]],
        )
        expect(
            "exported rename: updates (rename ...) left side only, leaves alias in body untouched",
            "(import (rename (app greet) (welcome say-hi)))" in after[uris["ren.bjo"]]
            and "(say-hi s)" in after[uris["ren.bjo"]],
            after[uris["ren.bjo"]],
        )
        expect(
            "exported rename: preserves (prefix ...) affix in importer body",
            '(import (prefix (app greet) "g-"))' in after[uris["pref.bjo"]]
            and "(g-welcome s)" in after[uris["pref.bjo"]],
            after[uris["pref.bjo"]],
        )
        expect(
            "exported rename: preserves nested (postfix (only ...)) clause and body",
            '(import (postfix (only (app greet) welcome) "-fn"))' in after[uris["post.bjo"]]
            and "(welcome-fn s)" in after[uris["post.bjo"]],
            after[uris["post.bjo"]],
        )
        expect(
            "exported rename: skips importer that shadows with its own top-level def",
            uris["shadow.bjo"] not in changes,
            changes.get(uris["shadow.bjo"]),
        )
        expect(
            "exported rename: skips importer where a later import shadows the name",
            uris["shadow_import.bjo"] not in changes,
            changes.get(uris["shadow_import.bjo"]),
        )
        expect(
            "exported rename: updates explicit (re-export ...) and its downstream consumer",
            "(re-export welcome)" in after[uris["facade.bjo"]]
            and "(welcome s)" in after[uris["consumer.bjo"]],
            (after[uris["facade.bjo"]], after[uris["consumer.bjo"]]),
        )
        expect(
            "exported rename: propagates through (re-export (everything-from ...))",
            "(re-export (everything-from (app greet)))" in after[uris["facade_all.bjo"]]
            and "(welcome s)" in after[uris["consumer_all.bjo"]],
            (after[uris["facade_all.bjo"]], after[uris["consumer_all.bjo"]]),
        )
        expect(
            "exported rename: updates relative file importer",
            '(import "greet.bjo")' in after[uris["rel.bjo"]]
            and "(welcome s)" in after[uris["rel.bjo"]],
            after[uris["rel.bjo"]],
        )

        # 2. Rename initiated from a call site in an importer (including unsaved buffer changes).
        unsaved_plain = files["plain.bjo"] + '\n(: extra (-> string string))\n(defun (extra s) (greet s))\n'
        server.send(
            "textDocument/didOpen",
            {"textDocument": {"uri": uris["plain.bjo"], "languageId": "bjolang", "version": 1, "text": unsaved_plain}},
        )
        prep = server.send(
            "textDocument/prepareRename",
            {
                "textDocument": {"uri": uris["plain.bjo"]},
                "position": position_of(unsaved_plain, "(greet clash)", 0, 1),
            },
            request=True,
        )
        expect(
            "exported rename: prepareRename works from call site in importer",
            "result" in prep and prep["result"] and prep["result"]["placeholder"] == "greet",
            prep,
        )
        from_call = server.send(
            "textDocument/rename",
            {
                "textDocument": {"uri": uris["plain.bjo"]},
                "position": position_of(unsaved_plain, "(greet clash)", 0, 1),
                "newName": "welcome",
            },
            request=True,
        )
        expect("exported rename: succeeds from call site in importer", "result" in from_call, from_call)
        call_after = apply_changes(dict(texts_by_uri, **{uris["plain.bjo"]: unsaved_plain}), from_call["result"]["changes"])
        expect(
            "exported rename: from call site updates defining file and unsaved importer buffer",
            "(defun (welcome name)" in call_after[uris["greet.bjo"]]
            and "(welcome clash)" in call_after[uris["plain.bjo"]]
            and "(defun (extra s) (welcome s))" in call_after[uris["plain.bjo"]],
            (call_after[uris["greet.bjo"]], call_after[uris["plain.bjo"]]),
        )

        # 3. Cursor on module path segment in (import (app greet)) is refused.
        on_mod = server.send(
            "textDocument/prepareRename",
            {
                "textDocument": {"uri": uris["plain.bjo"]},
                "position": position_of(unsaved_plain, "(import (app greet))", 0, 13),
            },
            request=True,
        )
        expect("exported rename: refused on module path segment", "error" in on_mod, on_mod)

        # 4. Cross-module capture / collision checks in importers.
        local_cap = server.send(
            "textDocument/rename",
            {
                "textDocument": {"uri": uris["greet.bjo"]},
                "position": position_of(files["greet.bjo"], "(defun (greet name)", 0, 8),
                "newName": "clash",
            },
            request=True,
        )
        expect(
            "exported rename: refused when new name is captured by a local in an importer",
            "error" in local_cap and "'clash' is bound at" in local_cap["error"]["message"],
            local_cap,
        )
        top_cap = server.send(
            "textDocument/rename",
            {
                "textDocument": {"uri": uris["greet.bjo"]},
                "position": position_of(files["greet.bjo"], "(defun (greet name)", 0, 8),
                "newName": "taken",
            },
            request=True,
        )
        expect(
            "exported rename: refused when new name collides with a top-level def in an importer",
            "error" in top_cap and "'taken' is already defined in plain.bjo" in top_cap["error"]["message"],
            top_cap,
        )

        server.send("shutdown", request=True)
        server.send("exit")
        expect("exported rename: server exits cleanly", server.proc.wait(timeout=10) == 0)


def referencing_exported():
    """Cross-module textDocument/references across a workspace."""
    with tempfile.TemporaryDirectory() as tmp:
        src = os.path.join(tmp, "src")
        os.makedirs(src)
        os.makedirs(os.path.join(tmp, ".bjo"))
        with open(os.path.join(tmp, "manifest.bjodat"), "w") as f:
            f.write('(package (name (app)) (version "0.1.0"))\n')
        with open(os.path.join(tmp, ".bjo", "roots"), "w") as f:
            f.write(f'(roots (root (app) "{src}"))\n')

        files = {
            "greet.bjo": """(import (std prelude))
(export greet Shape)

(type (: Shape (Union (: Circle int) Empty)))

(: greet (-> string string))
(defun (greet name) (string-append "hello, " name))
""",
            "other_greet.bjo": """(import (std prelude))
(export greet)
(: greet (-> string string))
(defun (greet s) s)
""",
            "plain.bjo": """(import (std prelude))
(import (app greet))
(type (: Box (Record (: shape Shape))))
(: use-plain (-> string string))
(defun (use-plain s) (greet s))
(: make-shape (-> int Shape))
(defun (make-shape r) (Circle r))
""",
            "only_yes.bjo": """(import (std prelude))
(import (only (app greet) greet))
(defun (use-only s) (greet s))
""",
            "only_no.bjo": """(import (std prelude))
(import (only (app greet) Shape))
(defun (use-other s) s)
""",
            "renamed.bjo": """(import (std prelude))
(import (rename (app greet) (greet hi)))
(defun (use-hi s) (hi s))
""",
            "prefixed.bjo": """(import (std prelude))
(import (prefix (app greet) "g-"))
(defun (use-pref s) (g-greet s))
""",
            "shadowed_own.bjo": """(import (std prelude))
(import (app greet))
(defun (greet s) s)
(defun (use-own s) (greet s))
""",
            "shadowed_later.bjo": """(import (std prelude))
(import (app greet))
(import (app other_greet))
(defun (use-later s) (greet s))
""",
            "reexp.bjo": """(import (std prelude))
(import (app greet))
(re-export greet)
""",
            "via_reexp.bjo": """(import (std prelude))
(import (app reexp))
(defun (use-reexp s) (greet s))
""",
            "reexp_all.bjo": """(import (std prelude))
(import (app greet))
(re-export (everything-from (app greet)))
""",
            "via_reexp_all.bjo": """(import (std prelude))
(import (app reexp_all))
(defun (use-all s) (greet s))
""",
        }

        paths = {}
        uris = {}
        for name, content in files.items():
            p = os.path.join(src, name)
            paths[name] = p
            uris[name] = "file://" + p
            with open(p, "w") as f:
                f.write(content)

        server = Server()
        server.send(
            "initialize",
            {"processId": None, "rootUri": "file://" + tmp, "capabilities": {}},
            request=True,
        )
        server.send("initialized")
        server.diagnostics_after("textDocument/didOpen", uris["greet.bjo"], files["greet.bjo"])

        def refs(fname, needle, offset, include_decl=True):
            res = server.send(
                "textDocument/references",
                {
                    "textDocument": {"uri": uris[fname]},
                    "position": position_of(files[fname], needle, 0, offset),
                    "context": {"includeDeclaration": include_decl},
                },
                request=True,
            )["result"]
            out = {}
            for loc in res or []:
                b = os.path.basename(loc["uri"])
                text = files[b].split("\n")
                ln = loc["range"]["start"]["line"]
                tok = text[ln][loc["range"]["start"]["character"] : loc["range"]["end"]["character"]]
                out.setdefault(b, []).append((ln, tok))
            return out

        # 1. From defining module: finds all cross-module callers including rename/prefix/re-export,
        # skips non-matching only and shadowed importers.
        r = refs("greet.bjo", "(defun (greet name)", 8, include_decl=True)
        expect(
            "exported refs: finds defining file, plain, only, rename (both sides + body), prefix, re-exports",
            set(r.keys())
            == {
                "greet.bjo",
                "plain.bjo",
                "only_yes.bjo",
                "renamed.bjo",
                "prefixed.bjo",
                "reexp.bjo",
                "via_reexp.bjo",
                "via_reexp_all.bjo",
            },
            r,
        )
        expect(
            "exported refs: renamed.bjo includes clause (greet and hi) and body call (hi)",
            sorted(tok for _, tok in r["renamed.bjo"]) == ["greet", "hi", "hi"],
            r["renamed.bjo"],
        )
        expect(
            "exported refs: prefixed.bjo includes g-greet call",
            [tok for _, tok in r["prefixed.bjo"]] == ["g-greet"],
            r["prefixed.bjo"],
        )
        expect(
            "exported refs: omits non-matching only and shadowed importers",
            "only_no.bjo" not in r and "shadowed_own.bjo" not in r and "shadowed_later.bjo" not in r,
            r,
        )

        # 2. includeDeclaration=False drops the definition in greet.bjo but keeps uses.
        r_no_decl = refs("greet.bjo", "(defun (greet name)", 8, include_decl=False)
        def_line = line_of(files["greet.bjo"], "(defun (greet name)")
        expect(
            "exported refs: includeDeclaration=False excludes definition line in origin",
            all(ln != def_line for ln, _ in r_no_decl.get("greet.bjo", []))
            and "plain.bjo" in r_no_decl,
            r_no_decl,
        )

        # 3. Invoked from call sites in plain, prefixed, and renamed importers.
        r_plain = refs("plain.bjo", "(greet s)", 1)
        r_pref = refs("prefixed.bjo", "(g-greet s)", 1)
        r_ren = refs("renamed.bjo", "(hi s)", 1)
        expect("exported refs: from plain importer reaches full set", set(r_plain.keys()) == set(r.keys()), r_plain)
        expect("exported refs: from prefixed importer reaches full set", set(r_pref.keys()) == set(r.keys()), r_pref)
        expect("exported refs: from renamed importer reaches full set", set(r_ren.keys()) == set(r.keys()), r_ren)

        # 4. Exported type and its constructor across modules.
        r_type = refs("greet.bjo", "(: Shape", 3)
        expect(
            "exported refs: exported type found in defining file, record field, signature, and only clause",
            set(r_type.keys()) == {"greet.bjo", "plain.bjo", "only_no.bjo"}
            and len(r_type["plain.bjo"]) == 2,
            r_type,
        )
        r_ctor = refs("plain.bjo", "(Circle r)", 1)
        expect(
            "exported refs: constructor found in defining file and importer",
            set(r_ctor.keys()) == {"greet.bjo", "plain.bjo"},
            r_ctor,
        )

        server.send("shutdown", request=True)
        server.send("exit")
        expect("exported refs: server exits cleanly", server.proc.wait(timeout=10) == 0)


def rechecking():
    """A project whose files import one another: what saving one checks, and
    which of them an import can be added from."""
    lower = """(import (std prelude))
(export measure)

(: measure (-> string int))
(defun (measure s) (string-length s))
"""
    middle = """(import (std prelude))
(import (app lower))
(export twice)

(: twice (-> string int))
(defun (twice s) (* 2 (measure s)))
"""
    upper = """(import (std prelude))
(import (app middle))
(export thrice)

(: thrice (-> string int))
(defun (thrice s) (+ (string-length s) (twice s)))
"""
    apart = """(import (std prelude))
(export alone)

(: alone (-> int int))
(defun (alone n) (+ n 1))
"""
    files = {"lower": lower, "middle": middle, "upper": upper, "apart": apart}

    def errors(diagnostics):
        return [d["message"].splitlines()[0] for d in diagnostics if d["severity"] == 1]

    with tempfile.TemporaryDirectory() as tmp:
        project = os.path.join(tmp, "app")
        os.makedirs(os.path.join(project, "src"))
        os.makedirs(os.path.join(project, ".bjo"))
        with open(os.path.join(project, "manifest.bjodat"), "w") as f:
            f.write('(package (name (app)) (version "0.1.0"))\n')
        with open(os.path.join(project, ".bjo", "roots"), "w") as f:
            f.write(f'(roots (root (app) "{os.path.join(project, "src")}"))\n')

        def path(name):
            return os.path.join(project, "src", name + ".bjo")

        def uri(name):
            return "file://" + path(name)

        def write(name, text):
            with open(path(name), "w") as f:
                f.write(text)

        for name, text in files.items():
            write(name, text)
        server = Server()
        server.send("initialize", {"processId": None, "rootUri": None, "capabilities": {}}, request=True)
        server.send("initialized")
        for name, text in files.items():
            found = errors(server.diagnostics_after("textDocument/didOpen", uri(name), text))
            expect(f"rechecking: {name} checks", found == [], found)

        version = 1

        def saved(name, text):
            """The errors of `name` and of what imports it, after a save."""
            nonlocal version
            version += 1
            server.change(uri(name), text, version)
            write(name, text)
            for other in files:
                server.published(uri(other))
            found = {name: errors(server.diagnostics_after("textDocument/didSave", uri(name)))}
            for other in ["middle", "upper"]:
                found[other] = errors(server.next_diagnostics(uri(other)))
            return found

        broken = lower.replace("(-> string int)", "(-> int int)").replace("(string-length s)", "(+ s 1)")
        found = saved("lower", broken)
        expect("rechecking: the saved file checks", found["lower"] == [], found)
        expect("rechecking: a file that imports it gets its new error",
               any("'measure'" in m for m in found["middle"]), found)
        expect("rechecking: so does one that imports it through another", found["upper"] != [], found)
        server.send("textDocument/documentSymbol", {"textDocument": {"uri": uri("apart")}}, request=True)
        expect("rechecking: a file that does not import it is not checked", server.published(uri("apart")) == [])

        found = saved("lower", lower)
        expect("rechecking: undoing the change clears the errors", all(m == [] for m in found.values()), found)

        def titles(name, text, needle):
            nonlocal version
            version += 1
            server.change(uri(name), text, version)
            server.next_diagnostics(uri(name))
            at = position_of(text, needle, 0, 2)
            params = {"textDocument": {"uri": uri(name)}, "range": {"start": at, "end": at},
                      "context": {"diagnostics": []}}
            return [a["title"] for a in server.send("textDocument/codeAction", params, request=True)["result"] or []]

        found = titles("apart", apart + '(def n (thrice "a"))\n', "(thrice")
        expect("rechecking: an import is offered from the project", "Import (app upper)" in found, found)
        found = titles("lower", lower + '(def n (thrice "a"))\n', "(thrice")
        expect("rechecking: an import that would make a cycle is not offered", found == [], found)

        server.send("shutdown", request=True)
        server.send("exit")
        expect("rechecking: server exits cleanly", server.proc.wait(timeout=10) == 0)


def codelens():
    with tempfile.TemporaryDirectory() as tmp:
        path = os.path.join(tmp, "lenses.bjo")
        uri = "file://" + path
        initial = (
            "(import (std prelude))\n\n"
            "(: (-> int int))\n"
            "(defun (signed x) (+ x 1))\n\n"
            "(defun (inferred x) (+ x 1))\n"
        )
        with open(path, "w") as f:
            f.write(initial)

        server = Server()
        init = server.send(
            "initialize",
            {
                "processId": None,
                "rootUri": "file://" + tmp,
                "capabilities": {"workspace": {"codeLens": {"refreshSupport": True}}},
            },
            request=True,
        )["result"]["capabilities"]
        expect("codelens: advertises codeLensProvider", "codeLensProvider" in init, init)
        expect(
            "codelens: advertises bjolang.writeSignature command",
            "bjolang.writeSignature" in (init.get("executeCommandProvider") or {}).get("commands", []),
            init.get("executeCommandProvider"),
        )
        server.send("initialized")

        def wait_server_request(method):
            for i, m in enumerate(server.pending):
                if m.get("method") == method:
                    return server.pending.pop(i)
            while True:
                m = read(server.proc.stdout)
                if m.get("method") == method:
                    return m
                server.pending.append(m)

        server.diagnostics_after("textDocument/didOpen", uri, initial)
        refresh1 = wait_server_request("workspace/codeLens/refresh")
        expect("codelens: sends workspace/codeLens/refresh after check", refresh1.get("method") == "workspace/codeLens/refresh", refresh1)

        lenses = server.send("textDocument/codeLens", {"textDocument": {"uri": uri}}, request=True)["result"]
        expect(
            "codelens: only unsigned function gets a lens",
            len(lenses) == 1
            and lenses[0]["range"]["start"]["line"] == 5
            and lenses[0]["command"]["title"] == "(: (-> int int))"
            and lenses[0]["command"]["command"] == "bjolang.writeSignature",
            lenses,
        )

        # Updating the body updates the inferred CodeLens signature.
        updated = initial.replace("(defun (inferred x) (+ x 1))", "(defun (inferred x) (string-length x))")
        server.change(uri, updated, 2)
        server.next_diagnostics(uri)
        refresh2 = wait_server_request("workspace/codeLens/refresh")
        expect("codelens: refreshes after edit", refresh2.get("method") == "workspace/codeLens/refresh", refresh2)

        lenses = server.send("textDocument/codeLens", {"textDocument": {"uri": uri}}, request=True)["result"]
        expect(
            "codelens: lens updates to new inferred type",
            len(lenses) == 1 and lenses[0]["command"]["title"] == "(: (-> string int))",
            lenses,
        )

        # Clicking the lens executes the command and sends workspace/applyEdit.
        cmd = lenses[0]["command"]
        ans = server.send(
            "workspace/executeCommand",
            {"command": cmd["command"], "arguments": cmd["arguments"]},
            request=True,
        )
        expect("codelens: executeCommand succeeds", "result" in ans and ans["result"] is None, ans)
        apply_req = wait_server_request("workspace/applyEdit")
        expect("codelens: executeCommand sends workspace/applyEdit", apply_req.get("method") == "workspace/applyEdit", apply_req)

        edits = apply_req["params"]["edit"]["changes"][uri]
        lines = updated.splitlines(keepends=True)
        e = edits[0]
        sl, sc = e["range"]["start"]["line"], e["range"]["start"]["character"]
        el, ec = e["range"]["end"]["line"], e["range"]["end"]["character"]
        applied = "".join(lines[:sl]) + lines[sl][:sc] + e["newText"] + lines[el][ec:] + "".join(lines[el + 1:])
        expect(
            "codelens: edit inserts signature directly above unsigned defun",
            "(: (-> string int))\n(defun (inferred x) (string-length x))" in applied,
            applied,
        )

        # After applying the edit, no lenses remain.
        server.change(uri, applied, 3)
        server.next_diagnostics(uri)
        lenses = server.send("textDocument/codeLens", {"textDocument": {"uri": uri}}, request=True)["result"]
        expect("codelens: lens disappears once signature is written", lenses == [], lenses)

        server.send("shutdown", request=True)
        server.send("exit")
        expect("codelens: server exits cleanly", server.proc.wait(timeout=10) == 0)


def update_signature():
    with tempfile.TemporaryDirectory() as tmp:
        path = os.path.join(tmp, "update_sig.bjo")
        uri = "file://" + path
        src = (
            "(import (std prelude))\n\n"
            "(: (-> int int))\n"
            "(defun (ret-changed x) (int->string x))\n\n"
            "(: (-> int int))\n"
            "(defun (arg-changed x) (string-length x))\n\n"
            "(: arity-changed (-> int int))\n"
            "(defun (arity-changed x y) (+ x (+ y 1)))\n"
        )
        with open(path, "w") as f:
            f.write(src)

        server = Server()
        server.send(
            "initialize",
            {"processId": None, "rootUri": "file://" + tmp, "capabilities": {}},
            request=True,
        )
        server.send("initialized")
        diags = server.diagnostics_after("textDocument/didOpen", uri, src)

        def actions_at(line, col=2):
            pos = {"line": line, "character": col}
            return server.send(
                "textDocument/codeAction",
                {
                    "textDocument": {"uri": uri},
                    "range": {"start": pos, "end": pos},
                    "context": {"diagnostics": diags},
                },
                request=True,
            )["result"]

        def apply_one(text, action):
            e = action["edit"]["changes"][uri][0]
            lines = text.splitlines(keepends=True)
            sl, sc = e["range"]["start"]["line"], e["range"]["start"]["character"]
            el, ec = e["range"]["end"]["line"], e["range"]["end"]["character"]
            return "".join(lines[:sl]) + lines[sl][:sc] + e["newText"] + lines[el][ec:] + "".join(lines[el + 1:])

        # 1. Return type mismatch
        acts = actions_at(3)
        expect(
            "update-sig: offers return-type update",
            any(a["title"] == "Update the signature to (: (-> int string))" for a in acts),
            [a["title"] for a in acts],
        )
        a1 = [a for a in acts if a["title"] == "Update the signature to (: (-> int string))"][0]
        after1 = apply_one(src, a1)
        expect(
            "update-sig: replaces unnamed signature on return change",
            "(: (-> int string))\n(defun (ret-changed x) (int->string x))" in after1,
            after1,
        )

        # 2. Parameter type mismatch
        acts = actions_at(6)
        expect(
            "update-sig: offers parameter-type update",
            any(a["title"] == "Update the signature to (: (-> string int))" for a in acts),
            [a["title"] for a in acts],
        )

        # 3. Arity mismatch + named signature preservation
        acts = actions_at(9)
        expect(
            "update-sig: offers arity update preserving named signature",
            any(a["title"] == "Update the signature to (: arity-changed (-> int int int))" for a in acts),
            [a["title"] for a in acts],
        )
        a3 = [a for a in acts if a["title"] == "Update the signature to (: arity-changed (-> int int int))"][0]
        after3 = apply_one(src, a3)
        expect(
            "update-sig: replaces named signature cleanly",
            "(: arity-changed (-> int int int))\n(defun (arity-changed x y) (+ x (+ y 1)))" in after3,
            after3,
        )

        server.send("shutdown", request=True)
        server.send("exit")
        expect("update-sig: server exits cleanly", server.proc.wait(timeout=10) == 0)


if wanted("packages"):
    packages()

if wanted("rechecking"):
    rechecking()

if wanted("renaming_exported"):
    renaming_exported()

if wanted("referencing_exported"):
    referencing_exported()

if wanted("codelens"):
    codelens()

if wanted("update_signature"):
    update_signature()

sys.exit(1 if failures else 0)
