/// The F# compiler's lexer, run as ../src/main.bjo runs the port.
///
/// - `dump FILE...`: the tokens of each file, one to a line, in the text
///   ../src/main.bjo writes.
/// - `bench RUNS FILE...`: lexes every file once to warm up, then RUNS times,
///   and writes the time of each run and their median.
/// - `read FILE...`, `bench-read RUNS FILE...`: the same for `Pipeline.read`.
/// - `bench-cond RUNS STD FILE...`: times converting each `(cond ...)` form
///   and calling its transformer, as `Macro.expand` does.
/// - `expansions FILE...`: every macro expansion made while parsing each
///   file, as ../src/replay.bjo reads them. `bench-expansions RUNS FILE...`
///   times making them again.
/// - `parse FILE...`: the declarations each file parses to, a line per node.
/// - `normalize FILE...`: the same after `Normalize` and `LetRecify`.
/// - `unused FILE...`: what `Unused` reports about each file, as `Pipeline`
///   runs it after the parse: a line `ERROR message` or `WARN message` per
///   diagnostic, in the order `Unused` makes them.
/// - `builtins`: `Prelude.builtinNames`, a name to a line, sorted, which
///   ../src/main.bjo `normalize` reads.
/// - `macros FILE...`: the macros each file's parse can reach, as
///   ../src/main.bjo `parse` reads them.
module Program

open System
open System.Diagnostics
open System.IO
open System.Collections.Generic
open System.Text
open System.Reflection
open System.Text.RegularExpressions
open Microsoft.FSharp.Reflection
open Bjolang
open Bjolang.Ast
open Bjolang.Lexer

let private hex (n: int) = n.ToString "X"

/// `s` in double quotes, with `\`, `"` and the control characters escaped.
let private quoted (s: string) =
    let sb = StringBuilder()
    sb.Append '"' |> ignore
    let mutable i = 0

    while i < s.Length do
        let cp = Char.ConvertToUtf32(s, i)

        match cp with
        | 92 -> sb.Append "\\\\" |> ignore
        | 34 -> sb.Append "\\\"" |> ignore
        | 10 -> sb.Append "\\n" |> ignore
        | 13 -> sb.Append "\\r" |> ignore
        | 9 -> sb.Append "\\t" |> ignore
        | c when c < 32 || c = 127 -> sb.Append $"\\u{{%s{hex c}}}" |> ignore
        | c -> sb.Append(Char.ConvertFromUtf32 c) |> ignore

        i <- i + (if Char.IsSurrogatePair(s, i) then 2 else 1)

    sb.Append '"' |> ignore
    sb.ToString()

let private tokText (t: Token) =
    match t with
    | LParen -> "LParen"
    | RParen -> "RParen"
    | LBracket -> "LBracket"
    | RBracket -> "RBracket"
    | LBrace -> "LBrace"
    | RBrace -> "RBrace"
    | Hash -> "Hash"
    | Quote -> "Quote"
    | Comma -> "Comma"
    | CommaAt -> "CommaAt"
    | SynQuote -> "SynQuote"
    | Colon -> "Colon"
    | Dot -> "Dot"
    | Spread -> "Spread"
    | StringLit s -> "String " + quoted s
    | CharLit c -> $"Char %d{c}"
    | BoolLit v -> if v then "Bool true" else "Bool false"
    | ResolvedSymbol n -> "Resolved " + Name.text n
    | NumberLit s -> "Number " + s
    | Keyword n -> "Keyword " + Name.text n
    | Symbol n -> "Symbol " + Name.text n
    | QuotedSymbol n -> "Quoted " + Name.text n
    | TypeVar n -> "TypeVar " + Name.text n

let private dump (out: TextWriter) (path: string) =
    out.WriteLine("== " + path)

    try
        for t in tokenize path (File.ReadAllText path) do
            let r = t.Range
            out.WriteLine $"%d{r.Start.Line}:%d{r.Start.Column}-%d{r.End.Line}:%d{r.End.Column} %s{tokText t.Token}"
    with e ->
        out.WriteLine("ERROR " + e.Message)

let private range (r: Range) =
    $"%d{r.Start.Line}:%d{r.Start.Column}-%d{r.End.Line}:%d{r.End.Column}"

let private freshName = Regex(@"^&\d+__\d+$")

/// The forms of the file at `path`, a line per node, as ../src/main.bjo
/// writes them. A fresh name `&N__M` is written `&N__gK`, K by the order the
/// fresh names of the file first appear in.
let private dumpForms (out: TextWriter) (path: string) =
    out.WriteLine("== " + path)
    let renamed = Dictionary<string, string>()

    let rename (text: string) =
        if not (freshName.IsMatch text) then
            text
        else
            match renamed.TryGetValue text with
            | true, to' -> to'
            | _ ->
                let to' = $"%s{text.Substring(0, text.IndexOf '_')}__g%d{renamed.Count + 1}"
                renamed[text] <- to'
                to'

    let rec write (s: SExpr) (depth: int) =
        out.Write(String(' ', depth * 2))

        match s with
        | SAtom t ->
            let text =
                match t.Token with
                | Symbol n -> "Symbol " + rename (Name.text n)
                | tok -> tokText tok

            out.WriteLine $"%s{range t.Range} %s{text}"
        | SList(items, r) ->
            out.WriteLine $"%s{range r} List"

            for item in items do
                write item (depth + 1)

    try
        let forms, _ = Pipeline.read (tokenize path (File.ReadAllText path))

        for f in forms do
            write f 0
    with e ->
        out.WriteLine("ERROR " + e.Message)

let rec private nodeCount (s: SExpr) =
    match s with
    | SAtom _ -> 1
    | SList(items, _) -> 1 + List.sumBy nodeCount items

/// Runs `work` once to warm up, and then `runs` times. Writes how long the
/// first run took, what a run allocates, how long each run took and the
/// median. `work` returns the count `what` names.
let private timeRuns (runs: int) (what: string) (work: unit -> int) =
    let sw = Stopwatch.StartNew()
    let count = work ()
    sw.Stop()
    printfn $"%s{what} %d{count}"
    printfn $"first run %d{int sw.Elapsed.TotalMicroseconds} us"

    let times =
        [ for k in 0 .. runs - 1 do
              let before = GC.GetAllocatedBytesForCurrentThread()
              let sw = Stopwatch.StartNew()
              work () |> ignore
              sw.Stop()
              let after = GC.GetAllocatedBytesForCurrentThread()

              if k = 0 then
                  printfn $"allocated per run %d{(after - before) / 1024L} KB"

              int64 sw.Elapsed.TotalMicroseconds ]

    printfn "runs (us) %s" (times |> List.map string |> String.concat " ")
    printfn $"median %d{(List.sort times)[List.length times / 2]} us"

let private sourcesOf (paths: string list) =
    let sources = paths |> List.map (fun p -> p, File.ReadAllText p)
    let bytes = paths |> List.sumBy (fun p -> int (FileInfo(p).Length))
    printfn $"files %d{List.length paths}, bytes %d{bytes}"
    sources

let private bench (runs: int) (paths: string list) =
    let sources = sourcesOf paths

    timeRuns runs "tokens" (fun () ->
        let mutable total = 0

        for path, text in sources do
            try
                total <- total + List.length (tokenize path text)
            with _ ->
                ()

        total)

let private benchRead (runs: int) (paths: string list) =
    let files =
        [ for path, text in sourcesOf paths do
              match (try Some(tokenize path text) with _ -> None) with
              | Some tokens -> tokens
              | None -> () ]

    timeRuns runs "nodes" (fun () ->
        let mutable total = 0

        for tokens in files do
            try
                total <- total + (fst (Pipeline.read tokens) |> List.sumBy nodeCount)
            with _ ->
                ()

        total)

/// The `(cond ...)` forms in `s` and under it, added to `acc`.
let rec private condForms (acc: SExpr list) (s: SExpr) =
    match s with
    | SList(items, _) ->
        let inner = List.fold condForms acc items

        match items with
        | SAtom { Token = Symbol n } :: _ when Name.text n = "cond" -> s :: inner
        | _ -> inner
    | SAtom _ -> acc

/// Expands every `(cond ...)` form with the transformer of `(std core-macros)`
/// as `Macro.expand` calls it: converted with `Macro.syntaxOfSExpr`, then
/// called through reflection. The conversion back, `toSExpr`, is private to
/// `Macro` and not timed. Times the conversion alone, then conversion and call.
let private benchCond (runs: int) (stdDir: string) (paths: string list) =
    let forms =
        [ for path, text in sourcesOf paths do
              match (try Some(fst (Pipeline.read (tokenize path text))) with _ -> None) with
              | Some read -> yield! List.fold condForms [] read
              | None -> () ]

    let assembly = Reflection.Assembly.LoadFrom(Path.Combine(stdDir, "core-macros.dll"))
    let cond = assembly.GetType("BjoMod.std.core_macros_Module").GetMethod("cond")

    let inject =
        Func<BjolangRuntime.Symbol, Bjolang.Runtime.Syntax>(fun sym ->
            (Bjolang.Runtime.Syntax.SSym sym).WithOrigin(Bjolang.Runtime.SyntaxOrigin.CallSite))

    let compare =
        Func<Bjolang.Runtime.Syntax, Bjolang.Runtime.Syntax, bool>(fun a b ->
            not (isNull a.IdentifierName) && a.IdentifierName = b.IdentifierName)

    let expand (form: SExpr) =
        try
            cond.Invoke(null, [| box (Macro.syntaxOfSExpr form); box inject; box compare |]) |> ignore
            1
        with _ ->
            0

    printfn $"cond forms %d{List.length forms}"
    timeRuns runs "conversions" (fun () -> forms |> List.sumBy (fun f -> Macro.syntaxOfSExpr f |> ignore; 1))
    timeRuns runs "expansions" (fun () -> forms |> List.sumBy expand)

/// The kind of macro that expanded `form`, as the five tables tell them
/// apart: by the clause keyword, by a `#` head, by a bare capitalized name,
/// and otherwise by which table holds the name. `"macro|pattern"` if both do.
let private kindOf (name: Name) (form: SExpr) =
    match form with
    | SAtom _ -> "pattern"
    | SList(SAtom { Token = Keyword(Name.Is "for") } :: _, _) -> "clause"
    | SList(SAtom { Token = Keyword(Name.Is "acc") } :: _, _) -> "acc"
    | SList(SAtom { Token = Symbol head } :: _, _) when (Name.text head).StartsWith "#" -> "hash"
    | _ ->
        match Macro.tryImported name, Macro.tryImportedPattern name with
        | Some _, Some _ -> "macro|pattern"
        | None, Some _ -> "pattern"
        | _ -> "macro"

/// The transformer behind `name` of `kind`.
let private bindingOf (kind: string) (name: Name) =
    match kind with
    | "pattern" -> Macro.tryImportedPattern name
    | "hash" -> Macro.tryImportedHash name
    | "clause" -> Macro.tryImportedClause name
    | "acc" -> Macro.tryImportedAcc name
    | _ -> Macro.tryImported name

/// Parses each file with its imports, as the compiler does, and writes every
/// macro expansion made on the way, in the order the expander made them:
///
/// - `expand KIND NAME MODULE CLASS METHOD ASSEMBLY`, the transformer and
///   the module its templates are written in;
/// - the form it was given and, after `=>`, the form it returned with hygiene
///   applied, a line per node as `read` writes them, each range followed by
///   its module in brackets;
/// - `renamed`, each name hygiene renamed, as `fresh=original`.
///
/// A fresh name is written `base__gK`, K by the order the fresh names of the
/// file first appear in: hygiene's, and the reader's `&N__M`. A file whose
/// imports are not built fails, since nothing is built, and is written
/// `ERROR`. Set `BJOLANG_HOME` to the Bjolang tree, so that `(std ...)` is
/// found.
let private expansions (out: TextWriter) (paths: string list) =
    for path in paths do
        out.WriteLine("== " + path)
        let normal = Dictionary<string, string>()
        let fresh = HashSet<string>()

        let rename (text: string) =
            match normal.TryGetValue text with
            | true, to' -> to'
            | _ when fresh.Contains text || freshName.IsMatch text ->
                let cut = text.LastIndexOf("__", StringComparison.Ordinal)
                let to' = $"%s{text.Substring(0, cut)}__g%d{normal.Count + 1}"
                normal[text] <- to'
                to'
            | _ -> text

        let rec write (s: SExpr) (depth: int) =
            out.Write(String(' ', depth * 2))
            let r = getRange s

            match s with
            | SAtom t ->
                let text =
                    match t.Token with
                    | Symbol n -> "Symbol " + rename (Name.text n)
                    | tok -> tokText tok

                out.WriteLine $"%s{range r} [%s{r.Module}] %s{text}"
            | SList(items, _) ->
                out.WriteLine $"%s{range r} [%s{r.Module}] List"

                for item in items do
                    write item (depth + 1)

        let observe (name: Name) (_: Range) (form: SExpr) (expanded: SExpr) (renamed: Map<Name, Name>) =
            let kind = kindOf name form

            let where =
                match bindingOf (if kind = "macro|pattern" then "macro" else kind) name with
                | Some b ->
                    $"%s{b.ModuleName} %s{b.Method.DeclaringType.FullName} %s{b.Method.Name} %s{b.Method.DeclaringType.Assembly.Location}"
                | None -> "? ? ? ?"

            out.WriteLine $"expand %s{kind} %s{Name.text name} %s{where}"
            write form 1
            out.WriteLine "=>"

            for kv in renamed do
                fresh.Add(Name.text kv.Key) |> ignore

            write expanded 1

            let pairs =
                renamed
                |> Seq.map (fun kv -> rename (Name.text kv.Key), Name.text kv.Value)
                |> Seq.sort
                |> Seq.map (fun (f, o) -> $"%s{f}=%s{o}")

            out.WriteLine("renamed " + String.concat " " pairs)

        try
            Compilation.inNew (fun () ->
                // The compiler that built the standard library, so that its
                // `.dll`s are current. This one is a copy built with the harness.
                Paths.compilerAssembly.Value <- Path.Combine(Paths.root, "bin", "compiler", "Bjolang.dll")
                Macro.observe.Value <- Some observe
                Pipeline.loadModuleGraph path |> ignore)
        with e ->
            let first = e.Message.Split('\n')[0]
            out.WriteLine("ERROR " + first)

/// Loads each file's module graph, as `expansions` does, and writes the
/// macros its parse could reach, as `bjoc parse` reads them:
///
/// - `== path`, then `KIND NAME MODULE CLASS METHOD ASSEMBLY` per binding,
///   KIND one of `macro`, `pattern`, `hash`, `clause` and `acc`;
/// - `exports MODULE NAME QUALIFIED...` the first time a module is named:
///   what the module exports, each followed by the name rule 2 of
///   `Macro.resolveIntroduced` qualifies it to. A name may hold `=`;
/// - `offered file PATH NAME...` or `offered module A/B NAME...` per import
///   edge: the names `(everything-from ...)` re-exports from it;
/// - `plain NAME...`: the names the imports bind as something other than a
///   macro, which `takeMacroExports` keeps in an `(export ...)`;
/// - `ambiguous NAME module|alone MODULE...` per value name two imports offer
///   as different things (`Diagnostics.ambiguousImports`): whether it arrives
///   with its module, and the modules that offer it.
///
/// A file whose imports are not built is written `ERROR`.
let private macros (out: TextWriter) (paths: string list) =
    let written = HashSet<string>()

    for path in paths do
        out.WriteLine("== " + path)

        try
            let full = Path.GetFullPath path
            let mutable imports = []

            Pipeline.importNamesProbe.Value <-
                fun file offered plain ->
                    if file = full then
                        let ambiguous =
                            Diagnostics.ambiguousImports.Value
                            |> Map.tryFind (Naming.moduleKeyOfPath file)
                            |> Option.defaultValue Map.empty
                            |> Map.toList
                            |> List.choose (fun ((space, name), entry) ->
                                match space with
                                | Diagnostics.ValueName -> Some(name, entry)
                                | _ -> None)

                        imports <- [ offered, List.ofSeq plain, ambiguous ]

            let state =
                Compilation.inNew (fun () ->
                    Paths.compilerAssembly.Value <- Path.Combine(Paths.root, "bin", "compiler", "Bjolang.dll")
                    Pipeline.loadModuleGraph path |> ignore
                    Macro.snapshot ())

            let write kind (bindings: (Name * Macro.MacroBinding) list) =
                for (name, b) in bindings do
                    if written.Add b.ModuleName then
                        let names =
                            b.Exports
                            |> Seq.map (fun kv ->
                                let home = if kv.Value = "" then b.ModuleName else kv.Value
                                $"%s{Name.text kv.Key} %s{Naming.qualifiedBinding home (Name.text kv.Key)}")

                        out.WriteLine("exports " + b.ModuleName + " " + String.concat " " names)

                    out.WriteLine
                        $"%s{kind} %s{Name.text name} %s{b.ModuleName} %s{b.Method.DeclaringType.FullName} %s{b.Method.Name} %s{b.Method.DeclaringType.Assembly.Location}"

            write "macro" state.Bindings
            write "pattern" state.PatternBindings
            write "hash" state.HashBindings
            write "clause" state.ClauseBindings
            write "acc" state.AccBindings

            let names (ns: Name list) =
                ns |> List.map (fun n -> " " + Name.text n) |> String.concat ""

            for offered, plain, ambiguous in imports do
                for importPath, ns in offered do
                    let spelled =
                        match importPath with
                        | RelativePath file -> "file " + file
                        | ModulePath parts -> "module " + String.concat "/" parts

                    out.WriteLine("offered " + spelled + names ns)

                out.WriteLine("plain" + names plain)

                for name, (modules, withModule) in ambiguous do
                    let arrives = if withModule then "module" else "alone"
                    out.WriteLine($"ambiguous %s{name} %s{arrives} " + String.concat " " modules)

        with e ->
            let first = e.Message.Split('\n')[0]
            out.WriteLine("ERROR " + first)

/// Times what `Macro.expandIn` does for each expansion the F# compiler makes
/// while parsing `paths`: `Macro.syntaxOfSExpr`, the transformer called
/// through reflection, and `toSExpr`, which is private and is called through a
/// delegate. Not its depth count or `Hygiene.noteIntroduced`. The expansions
/// are collected as `expansions` does, and timed together `runs` times.
let private benchExpansions (runs: int) (paths: string list) =
    let macroType = typeof<Macro.MacroBinding>.DeclaringType

    let toSExpr =
        macroType.GetMethod("toSExpr", BindingFlags.NonPublic ||| BindingFlags.Static)
            .CreateDelegate(typeof<Func<Dictionary<Name, Name>, string, Range, Bjolang.Runtime.Syntax, SExpr>>)
        :?> Func<Dictionary<Name, Name>, string, Range, Bjolang.Runtime.Syntax, SExpr>

    let inject =
        Func<BjolangRuntime.Symbol, Bjolang.Runtime.Syntax>(fun sym ->
            (Bjolang.Runtime.Syntax.SSym sym).WithOrigin(Bjolang.Runtime.SyntaxOrigin.CallSite))

    let compare =
        Func<Bjolang.Runtime.Syntax, Bjolang.Runtime.Syntax, bool>(fun a b ->
            let an = a.IdentifierName
            let bn = b.IdentifierName
            not (isNull an) && not (isNull bn) && Gensym.baseName an = Gensym.baseName bn)

    let collected = List<Macro.MacroBinding * SExpr>()

    for path in paths do
        try
            Compilation.inNew (fun () ->
                Paths.compilerAssembly.Value <- Path.Combine(Paths.root, "bin", "compiler", "Bjolang.dll")

                let observe (name: Name) (_: Range) (form: SExpr) (_: SExpr) (_: Map<Name, Name>) =
                    let kind = kindOf name form

                    match bindingOf (if kind = "macro|pattern" then "macro" else kind) name with
                    | Some b -> collected.Add((b, form))
                    | None -> ()

                Macro.observe.Value <- Some observe
                Pipeline.loadModuleGraph path |> ignore)
        with _ ->
            ()

    let expandAll () =
        let mutable made = 0

        for b, form in collected do
            try
                let result =
                    b.Method.Invoke(null, [| box (Macro.syntaxOfSExpr form); box inject; box compare |])
                    :?> Bjolang.Runtime.Syntax

                toSExpr.Invoke(Dictionary<Name, Name>(), b.ModuleName, getRange form, result) |> ignore
                made <- made + 1
            with _ ->
                ()

        made

    printfn $"expansions collected %d{collected.Count}"
    timeRuns runs "expansions" expandAll

/// The AST fields of type `int` that hold a number, as (case, field index).
/// `Name` is `int<name>`, and the measure is gone at run time, so every other
/// `int` is written as a name.
let private plainInts = set [ "PChar", 0; "EChar", 0; "DTrait", 2 ]

/// A name the compiler made: hygiene's `base__N`, the parser's own
/// `Gensym.fresh`, and the reader's `&N__M`.
let private madeName = Regex(@"__\d+$")

/// Parses each file with its imports, as the compiler does, and writes the
/// module `Pipeline.loadModuleGraph` returns for it, without the
/// declarations its imports carry in, a line per node, indented by two
/// spaces a level:
///
/// - A union case is its name, then its fields that are leaves. Each field
///   that is not is a line of its own below it, in order.
/// - A record is `{}`, then its leaf fields as `Field=value`. Each other
///   field is a line below it that starts `Field=`.
/// - A list is `[]` when empty, else `List`, with a line per item. A tuple is
///   `Tuple`, with a line per item. `None` is `None`.
/// - Leaves: a string in double quotes, `#t` and `#f`, a number, a name, and a
///   range as `L:C-L:C[module]`, without the module when it is the file's.
/// - A made name is written `base__gK`, K by the order the made names of the
///   file first appear in.
///
/// A file whose imports are not built fails, and is written `ERROR`.
///
/// `transform` is applied to every declaration `loadModuleGraph` returns,
/// before the file's own module is picked out: `id` for the parse, the
/// passes after it for `normalize`.
let private parsed (transform: Decl list -> Decl list) (out: TextWriter) (paths: string list) =
    for path in paths do
        out.WriteLine("== " + path)
        let normal = Dictionary<string, string>()
        let key = Naming.moduleKeyOfPath (Path.GetFullPath path)

        let name (n: Name) =
            let text = Name.text n

            match normal.TryGetValue text with
            | true, to' -> to'
            | _ when madeName.IsMatch text ->
                let cut = text.LastIndexOf("__", StringComparison.Ordinal)
                let to' = $"%s{text.Substring(0, cut)}__g%d{normal.Count + 1}"
                normal[text] <- to'
                to'
            | _ -> text

        let isList (t: Type) =
            t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<list<obj>>

        /// The text of `v` if it is a leaf.
        let leaf (plain: bool) (v: obj) : string option =
            match v with
            | null -> Some "None"
            | :? string as s -> Some(quoted s)
            | :? bool as b -> Some(if b then "#t" else "#f")
            | :? int as i -> Some(if plain then string i else name (LanguagePrimitives.Int32WithMeasure i))
            | :? Range as r when r.Module = key -> Some(range r)
            | :? Range as r -> Some $"%s{range r}[%s{r.Module}]"
            | _ ->
                let t = v.GetType()

                if isList t then
                    if Seq.isEmpty (v :?> Collections.IEnumerable |> Seq.cast<obj>) then Some "[]" else None
                elif FSharpType.IsUnion(t, true) then
                    let case, fields = FSharpValue.GetUnionFields(v, t, true)
                    if fields.Length = 0 then Some case.Name else None
                elif FSharpType.IsTuple t || FSharpType.IsRecord(t, true) then None
                else Some $"?%s{t.Name}"

        let rec write (depth: int) (prefix: string) (v: obj) =
            let indent = String(' ', depth * 2)

            match leaf false v with
            | Some text -> out.WriteLine(indent + prefix + text)
            | None ->
                let t = v.GetType()

                // Leaf fields on the line, the others below it.
                let node (head: string) (fields: (string * bool * obj) list) =
                    let leaves, rest =
                        fields
                        |> List.map (fun (label, plain, f) -> label, f, leaf plain f)
                        |> List.partition (fun (_, _, l) -> l.IsSome)

                    let inline' = leaves |> List.map (fun (label, _, l) -> label + l.Value)
                    out.WriteLine(indent + prefix + String.Join(" ", head :: inline'))

                    for label, f, _ in rest do
                        write (depth + 1) label f

                if isList t then
                    node "List" (v :?> Collections.IEnumerable |> Seq.cast<obj> |> Seq.map (fun x -> "", false, x) |> List.ofSeq)
                elif FSharpType.IsTuple t then
                    node "Tuple" (FSharpValue.GetTupleFields v |> Seq.map (fun x -> "", false, x) |> List.ofSeq)
                elif FSharpType.IsRecord(t, true) then
                    let props = FSharpType.GetRecordFields(t, true)

                    node "{}" [ for p in props -> p.Name + "=", false, p.GetValue v ]
                else
                    let case, fields = FSharpValue.GetUnionFields(v, t, true)

                    node case.Name [ for i in 0 .. fields.Length - 1 -> "", plainInts.Contains(case.Name, i), fields[i] ]

        try
            Compilation.inNew (fun () ->
                Paths.compilerAssembly.Value <- Path.Combine(Paths.root, "bin", "compiler", "Bjolang.dll")
                let decls, _, _, _, _, _, _, _, _, _, _ = Pipeline.loadModuleGraph path
                let decls = transform decls

                // The file's own module. The others are the declarations its
                // imports carry in.
                match decls |> List.tryFind (function DModule(n, _, _) -> Name.text n = key | _ -> false) with
                | Some d -> write 0 "" (box d)
                | None -> out.WriteLine("NO MODULE " + key))
        with e ->
            let first = e.Message.Split('\n')[0]
            out.WriteLine("ERROR " + first)

/// The diagnostics collected since the first `skip`, as `(isError, message)`.
/// The store is private to `Diagnostics`, so it is read by reflection.
let private collectedSince (skip: int) : (bool * string) list =
    let diagnostics = typeof<Diagnostics.Diagnostic>.DeclaringType
    let flags = BindingFlags.Static ||| BindingFlags.NonPublic ||| BindingFlags.Public

    let store =
        match diagnostics.GetProperty("collected", flags) with
        | null -> diagnostics.GetField("collected", flags).GetValue null
        | p -> p.GetValue null

    let current = store.GetType().GetProperty("Current").GetValue store :?> Collections.IEnumerable

    [ for d in Seq.cast<Diagnostics.Diagnostic> current -> d.Severity = Diagnostics.Error, d.Message ]
    |> List.skip skip

/// Writes what `Unused` reports about each file in `paths`: `ERROR` and the
/// first line of each error, `WARN` and the first line of each warning. A
/// file the parse gate stops is written `GATED`, and one that fails to load
/// `FAILED` and the message's first line.
let private unused (out: TextWriter) (paths: string list) =
    let firstLine (m: string) = m.Split('\n')[0]

    for path in paths do
        out.WriteLine("== " + path)

        try
            Compilation.inNew (fun () ->
                Paths.compilerAssembly.Value <- Path.Combine(Paths.root, "bin", "compiler", "Bjolang.dll")
                let decls, _, _, _, _, _, _, _, _, _, _ = Pipeline.loadModuleGraph path

                if Diagnostics.hasErrors () then
                    out.WriteLine "GATED"
                else
                    let before = (collectedSince 0).Length

                    let raised =
                        try
                            match List.tryLast decls with
                            | Some(DModule(_, inner, _)) ->
                                Unused.rejectNames inner
                                Unused.warn true inner
                            | _ -> ()

                            None
                        with e ->
                            Some e.Message

                    raised |> Option.iter (fun m -> out.WriteLine("ERROR " + firstLine m))

                    for isError, m in collectedSince before do
                        out.WriteLine((if isError then "ERROR " else "WARN ") + firstLine m))
        with e ->
            out.WriteLine("FAILED " + firstLine e.Message)

[<EntryPoint>]
let main args =
    let out = new StreamWriter(Console.OpenStandardOutput(), UTF8Encoding false)

    let code =
        match List.ofArray args with
        | "dump" :: paths ->
            for p in paths do
                dump out p

            0
        | "bench" :: runs :: paths ->
            out.Flush()
            bench (int runs) paths
            0
        | "read" :: paths ->
            for p in paths do
                dumpForms out p

            0
        | "bench-expansions" :: runs :: paths ->
            out.Flush()
            benchExpansions (int runs) paths
            0
        // With BJOLANG_TIMING set, the compiler's phase totals go to stderr.
        | "parse" :: paths ->
            parsed id out paths
            Timing.report ()
            0
        // The module after the passes between the parse and the type check,
        // as `Pipeline` runs them: `Normalize`, then `LetRecify`.
        | "unused" :: paths ->
            unused out paths
            0
        | [ "builtins" ] ->
            for n in Prelude.builtinNames |> Seq.map Name.text |> Seq.sort do
                out.WriteLine n
            0
        | "normalize" :: paths ->
            parsed (Normalize.normalizeModuleWith Prelude.builtinNames >> LetRecify.letrecifyModule) out paths
            0
        // Each file's module key, `path key` on a line: what `bjoc parse` reads
        // until bjoc computes keys itself.
        | "keys" :: paths ->
            for p in paths do
                out.WriteLine(p + " " + Naming.moduleKeyOfPath (Path.GetFullPath p))
            0
        | "expansions" :: paths ->
            expansions out paths
            0
        | "macros" :: paths ->
            macros out paths
            0
        | "bench-cond" :: runs :: stdDir :: paths ->
            out.Flush()
            benchCond (int runs) stdDir paths
            0
        | "bench-read" :: runs :: paths ->
            out.Flush()
            benchRead (int runs) paths
            0
        | _ ->
            out.WriteLine "usage: LexBench dump|read FILE... | LexBench bench|bench-read RUNS FILE..."
            1

    out.Flush()
    code
