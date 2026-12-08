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
/// - `prelude`: the environment the type checker starts from, raw.
/// - `prelude-schemes`: its bindings' schemes, as `typed` writes schemes.
/// - `unify-pairs`: unification of each pair of them.
/// - `start-env FILE`: the environment the file's own module is checked in,
///   raw.
/// - `imports FILE...`: the declarations and facts each file's imports carry
///   into its compilation, raw, for bjoc to read until it loads imports.
/// - `metadata DLL...`: the Bjolang metadata in each assembly's `.bjoi`, as
///   `ModuleMetadata.deserialize` reads it and ../src/main.bjo writes it.
/// - `typed FILE...`: each file's module as the type checker returns it, the
///   schemes of its top-level names, and the diagnostics.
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

/// A namer of fresh names: a fresh name `&N__M` is written `&N__gK`, K by
/// the order the fresh names first reach it.
let private freshRenamer () : string -> string =
    let renamed = Dictionary<string, string>()

    fun (text: string) ->
        if not (freshName.IsMatch text) then
            text
        else
            match renamed.TryGetValue text with
            | true, to' -> to'
            | _ ->
                let to' = $"%s{text.Substring(0, text.IndexOf '_')}__g%d{renamed.Count + 1}"
                renamed[text] <- to'
                to'

/// `s`, a line per node, indented by `depth`, as ../src/main.bjo writes it.
let rec private writeForm (out: TextWriter) (rename: string -> string) (s: SExpr) (depth: int) =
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
            writeForm out rename item (depth + 1)

/// The forms of the file at `path`, a line per node, as ../src/main.bjo
/// writes them. A fresh name `&N__M` is written `&N__gK`, K by the order the
/// fresh names of the file first appear in.
let private dumpForms (out: TextWriter) (path: string) =
    out.WriteLine("== " + path)
    let rename = freshRenamer ()

    try
        let forms, _ = Pipeline.read (tokenize path (File.ReadAllText path))

        for f in forms do
            writeForm out rename f 0
    with e ->
        out.WriteLine("ERROR " + e.Message)

/// The Bjolang metadata of the assembly at `dll`, as ../src/main.bjo writes
/// it: each field's name and count, then its items. A code field is its line
/// count, start and end, then its forms at shift 0.
let private dumpMetadata (out: TextWriter) (dll: string) =
    out.WriteLine("== " + dll)
    let rename = freshRenamer ()

    try
        let mvid = Bjolang.Runtime.BjoInterfaceFile.MvidOf dll
        let mutable section = ArraySegment<byte>()
        let mutable docs = ""

        match Bjolang.Runtime.BjoInterfaceFile.Read(dll, mvid, false, &section, &docs) with
        | Bjolang.Runtime.BjoInterfaceFile.Status.Ok ->
            let m = ModuleMetadata.deserialize dll section
            let pos (p: Position) = $"%d{p.Line}:%d{p.Column}"

            let code (indent: string) (c: ModuleMetadata.Code) =
                out.WriteLine $"%s{indent}CODE %d{c.Lines} %s{pos c.Start} %s{pos c.End}"

                for f in c.Forms 0 do
                    writeForm out rename f (indent.Length / 2 + 1)

            let field (name: string) (items: 'a list) (each: 'a -> unit) =
                out.WriteLine $"%s{name} %d{items.Length}"

                for item in items do
                    each item

            let str (s: string) = out.WriteLine("  " + quoted s)
            let pair (a: string, b: string) = out.WriteLine $"  %s{quoted a} %s{quoted b}"
            let pairs (indent: string) (ps: (string * string) list) =
                out.WriteLine $"%s{indent}PAIRS %d{ps.Length}"

                for (a, b) in ps do
                    out.WriteLine $"%s{indent}  %s{quoted a} %s{quoted b}"

            let strs (indent: string) (xs: string list) =
                let joined = xs |> List.map quoted |> String.concat " "
                out.WriteLine $"%s{indent}STRINGS %d{xs.Length} %s{joined}"

            let reExported (t: ModuleMetadata.ReExportedType<ModuleMetadata.Code>) =
                out.WriteLine $"  TYPE %s{quoted t.Name} %s{quoted t.Key} %s{quoted t.OriginModule}"
                code "    " t.Decl

            let macro (e: ModuleMetadata.MacroEntry) =
                out.WriteLine $"  MACRO %s{quoted e.Name} %s{quoted e.ModuleName} %s{quoted e.Transformer}"

            let flag b = if b then "1" else "0"

            out.WriteLine $"VERSION %d{m.Version}"
            field "DEPS" m.Deps str
            field "TYPE-DECLS" m.TypeDecls (code "  ")
            field "RE-EXPORTED-TYPES" m.ReExportedTypes reExported
            field "CARRIED-TYPES" m.CarriedTypes reExported
            field "EXTERN-DECLS" m.ExternDecls (code "  ")
            field "TRAIT-DECLS" m.TraitDecls (code "  ")
            field "TRAIT-ORIGINS" m.TraitOrigins pair
            field "IMPL-DECLS" m.ImplDecls (code "  ")

            field "DEFS" m.Defs (fun d ->
                let origin =
                    match d.Origin with
                    | Some(a, b) -> $"%s{quoted a} %s{quoted b}"
                    | None -> "-"

                out.WriteLine
                    $"  DEF %s{quoted d.Name} %s{origin} %s{flag d.IsMethod} %s{flag d.IsMutable} %s{flag d.IsImplicit} %s{quoted d.Deprecated}"

                code "    " d.Signature)

            field "INLINE-TEMPLATES" m.InlineTemplates (fun t ->
                out.WriteLine
                    $"  TEMPLATE %s{quoted t.TraitName} %s{quoted t.MethodName} %s{quoted t.ImplKey} %s{quoted t.OriginModule}"

                strs "    " t.Params
                code "    " t.Body
                pairs "    " t.Qualification)

            field "MACROS" m.Macros macro
            field "PATTERN-MACROS" m.PatternMacros macro
            field "HASH-MACROS" m.HashMacros macro
            field "CLAUSE-MACROS" m.ClauseMacros macro
            field "ACC-MACROS" m.AccMacros macro
            field "MACRO-TRAIT-METHODS" m.MacroTraitMethods str
            field "BLOCKING-DEFS" m.BlockingDefs str
            field "WAITING-DEFS" m.WaitingDefs str
            field "RUN-TIME-TYPE-PARAMS" m.RunTimeTypeParams str
            field "ELSEWHERE-PARAMS" m.ElsewhereParams str
            field "DOUBLE-DEFS" m.DoubleDefs str

            field "CONSTRAINED-BODIES" m.ConstrainedBodies (fun b ->
                out.WriteLine $"  BODY %s{quoted b.Name} %s{quoted b.OriginModule} %s{flag b.Inline}"
                strs "    " b.Params
                out.WriteLine $"    KEYWORDS %d{b.Keywords.Length}"

                for (k, c) in b.Keywords do
                    out.WriteLine $"      KEYWORD %s{quoted k}"
                    code "      " c

                code "    " b.Body
                pairs "    " b.Qualification)

            field "FRAMEWORKS" m.Frameworks str
            field "UNIT-DECLS" m.UnitDecls (code "  ")
            field "DEFECT-TYPES" m.DefectTypes str
            field "RAISING-DEFS" m.RaisingDefs str
        | status -> out.WriteLine $"STATUS %A{status}"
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
///   with its module, and the modules that offer it; `ambiguous-trait ...`
///   and `ambiguous-type ...` the same per trait and type name;
/// - `withheld NAME MODULE [TYPE]` per bare type or constructor name an
///   `only` or `except` leaves out (`Diagnostics.withheldNames`): the module,
///   and a constructor's type.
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
                                | Diagnostics.ValueName -> Some("ambiguous", name, entry)
                                | Diagnostics.TraitName -> Some("ambiguous-trait", name, entry)
                                | Diagnostics.TypeName -> Some("ambiguous-type", name, entry))

                        let withheld =
                            Diagnostics.withheldNames.Value
                            |> Map.tryFind (Naming.moduleKeyOfPath file)
                            |> Option.defaultValue Map.empty
                            |> Map.toList

                        imports <- [ offered, List.ofSeq plain, ambiguous, withheld ]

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

            for offered, plain, ambiguous, withheld in imports do
                for importPath, ns in offered do
                    let spelled =
                        match importPath with
                        | RelativePath file -> "file " + file
                        | ModulePath parts -> "module " + String.concat "/" parts

                    out.WriteLine("offered " + spelled + names ns)

                out.WriteLine("plain" + names plain)

                for space, name, (modules, withModule) in ambiguous do
                    let arrives = if withModule then "module" else "alone"
                    out.WriteLine($"%s{space} %s{name} %s{arrives} " + String.concat " " modules)

                for name, (provider, typeName) in withheld do
                    let typePart = typeName |> Option.map (fun t -> " " + t) |> Option.defaultValue ""
                    out.WriteLine($"withheld %s{name} %s{provider}%s{typePart}")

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

/// The fields of type `int` that hold a number, as (case, field index), in the
/// AST and the typed tree. `Name` is `int<name>`, and the measure is gone at
/// run time, so every other `int` is written as a name.
let private plainInts =
    set
        [ "PChar", 0
          "EChar", 0
          "DTrait", 2
          "TPChar", 0
          "TChar", 0
          "TRecur", 0
          "TRecur", 1
          "TEventHandler", 4
          "TTrait", 3
          "TImpl", 2
          "ValueSlot", 0
          "ValueSlot", 1 ]

/// The record fields that hold numbers, or lists of them.
let private plainFields =
    set [ "HoleArity"; "MandatoryCount"; "Positions"; "StringIns"; "ValueSlots"; "ElsewhereParams"; "Pi" ]

/// `RunTimeTypeParams` pairs a number with a name, and a tuple's elements
/// share one `plain` flag: the numbers are written as `int64`, which is
/// always a number.
let private indexedNames (label: string) (x: obj) : obj =
    match label, x with
    | "RunTimeTypeParams=", (:? Map<string * int, (int * int) list> as m) ->
        box (m |> Map.map (fun _ ps -> ps |> List.map (fun (i, n) -> int64 i, n)))
    | _ -> x

/// A name the compiler made: hygiene's `base__N`, the parser's own
/// `Gensym.fresh`, and the reader's `&N__M`.
let private madeName = Regex(@"__\d+$")

let private isGeneric (def: Type) (t: Type) =
    t.IsGenericType && t.GetGenericTypeDefinition() = def

/// How `Dumper` takes a value of a type apart, made once per type: the
/// reflection that finds it is the most of a dump's time otherwise.
type private Shape =
    /// A list or a set, by its head.
    | SItems of string
    /// A map, and a map entry as a tuple of its key and value.
    | SMap of (obj -> obj)
    | SLazy of (obj -> obj)
    | STuple of (obj -> obj[])
    /// The labels, `Field=`, which of them hold numbers, and the fields.
    | SRecord of string[] * bool[] * (obj -> obj[])
    /// The tag, and per case its name, which of its fields are plain
    /// numbers (`plainInts`), and its fields.
    | SUnion of (obj -> int) * (string * bool[] * (obj -> obj[]))[]
    /// Any other collection: its items, and an item that is a key-value pair
    /// as a tuple of the two. The CHAMP map of `NameMap` is one.
    | SEnum
    | SOther of string

/// A `KeyValuePair` as a tuple of its key and value, and anything else as
/// it is.
let private pairOf (x: obj) : obj =
    if isNull x then
        x
    else
        let t = x.GetType()

        if isGeneric typedefof<KeyValuePair<int, int>> t then
            box (t.GetProperty("Key").GetValue x, t.GetProperty("Value").GetValue x)
        else
            x

let private shapes = Dictionary<Type, Shape>()

let private shapeOf (t: Type) : Shape =
    match shapes.TryGetValue t with
    | true, shape -> shape
    | _ ->
        // A union case of fields is a subclass of its union.
        let u =
            if not (isNull t.BaseType) && FSharpType.IsUnion(t.BaseType, true) then t.BaseType else t

        let shape =
            if isGeneric typedefof<list<obj>> t then
                SItems "List"
            elif isGeneric typedefof<Set<int>> t then
                SItems "Set"
            elif isGeneric typedefof<Map<int, int>> t then
                let kvType = typedefof<KeyValuePair<int, int>>.MakeGenericType(t.GetGenericArguments())
                let key, value = kvType.GetProperty "Key", kvType.GetProperty "Value"
                SMap(fun kv -> box (key.GetValue kv, value.GetValue kv))
            elif isGeneric typedefof<Lazy<obj>> t then
                let value = t.GetProperty "Value"
                SLazy value.GetValue
            elif FSharpType.IsTuple t then
                STuple(FSharpValue.PreComputeTupleReader t)
            elif FSharpType.IsRecord(t, true) then
                let fields = FSharpType.GetRecordFields(t, true)
                let labels = fields |> Array.map (fun p -> p.Name + "=")
                let plain = fields |> Array.map (fun p -> plainFields.Contains p.Name)
                SRecord(labels, plain, FSharpValue.PreComputeRecordReader(t, true))
            elif FSharpType.IsUnion(u, true) then
                let cases =
                    FSharpType.GetUnionCases(u, true)
                    |> Array.map (fun c ->
                        let n = c.GetFields().Length
                        c.Name, Array.init n (fun i -> plainInts.Contains(c.Name, i)), FSharpValue.PreComputeUnionReader(c, true))

                SUnion(FSharpValue.PreComputeUnionTagReader(u, true), cases)
            elif typeof<Collections.IEnumerable>.IsAssignableFrom t then
                SEnum
            else
                SOther t.Name

        shapes[t] <- shape
        shape

/// What a dump does besides the generic cases.
type private DumpOptions =
    { /// Each name as it is, and each range with its module and file: what a
      /// reader needs to make the values again. Otherwise a made name is
      /// written `base__gK`, and a range without the module when it is the
      /// file's.
      Raw: bool }

/// Writes values a line per node, indented by two spaces a level:
///
/// - A union case is its name, then its fields that are leaves. Each field
///   that is not is a line of its own below it, in order.
/// - A record is `{}`, then its leaf fields as `Field=value`. Each other
///   field is a line below it that starts `Field=`.
/// - A list is `[]` when empty, else `List`, with a line per item. A tuple is
///   `Tuple`, with a line per item. `None` is `None`. A map is `Map`, with a
///   `Tuple` of key and value per entry, in the map's order, and a set is
///   `Set`, with a line per item. A lazy value is its value.
/// - Leaves: a string in double quotes, `#t` and `#f`, a number, a name, and a
///   range as `L:C-L:C[module]`, without the module when it is the file's.
///   Raw, a range is `L:C-L:C[module]"file"`.
/// - A made name is written `base__gK`, K by the order the made names of the
///   file first appear in, unless raw.
/// - Any other collection is `Items`, with a line per item, a key-value pair
///   as a `Tuple`.
/// - A type of the typed tree (`HMType`) is a leaf, written as `Type` below
///   describes, and so are an effect and a unit, unless raw. Raw, they are
///   written as the values they are, as everything else is.
/// - Raw, a node's fields keep their order, so that a reader can tell which
///   is which: its leaves are on its line only up to the first field that is
///   not one, and each field from there is a line below it.
///
/// `key` is the module of the file. One dumper is made per file, since the
/// numbering of made names and of unsolved variables is per file.
type private Dumper(out: TextWriter, key: string, opts: DumpOptions) =
    let normal = Dictionary<string, string>()
    let metas = Dictionary<int, string>()
    let effects = Dictionary<int, string>()
    let unitCells = Dictionary<int, string>()

    let numbered (table: Dictionary<int, string>) (prefix: string) (id: int) =
        match table.TryGetValue id with
        | true, s -> s
        | _ ->
            let s = $"%s{prefix}%d{table.Count + 1}"
            table[id] <- s
            s

    /// A name. An `int` that is not one is written `?int N`: a field
    /// `plainInts` or `plainFields` should list.
    member _.Name(n: Name) =
        let text = try Name.text n with _ -> null

        if isNull text then
            $"?int %d{int n}"
        elif opts.Raw then
            // A name with a space, a `dyn` type's key, is quoted, so that it
            // stays one token.
            if text.Contains ' ' then quoted text else text
        else
            match normal.TryGetValue text with
            | true, to' -> to'
            | _ when madeName.IsMatch text ->
                let cut = text.LastIndexOf("__", StringComparison.Ordinal)
                let to' = $"%s{text.Substring(0, cut)}__g%d{normal.Count + 1}"
                normal[text] <- to'
                to'
            | _ -> text

    member this.Range(r: Range) =
        if opts.Raw then $"%s{range r}[%s{r.Module}]%s{quoted r.File}"
        elif r.Module = key then range r
        else $"%s{range r}[%s{r.Module}]"

    /// An arrow: `->`, `-bjo->`, `-?->` (polymorphic), `-eN->` (an effect
    /// variable) and `-?eK->` for an unsolved cell, K by first appearance.
    member this.Arrow(e: TypedAST.Effect) =
        match e with
        | TypedAST.ESync -> "->"
        | TypedAST.EAsync -> "-bjo->"
        | TypedAST.EPoly -> "-?->"
        | TypedAST.EEffVar n -> $"-e%d{n}->"
        | TypedAST.EMeta { EValue = Some inner } -> this.Arrow inner
        | TypedAST.EMeta cell -> "-" + numbered effects "?e" cell.EId + "->"

    /// A unit: `[atom^exp ...]`, the atoms sorted by their text. An atom is a
    /// unit's key, `'v` for a variable, a made one as any made name, and
    /// `?uK` for an unsolved cell.
    member this.Unit(u: Units.UnitTerm) =
        let u = Units.prune u

        let atom (a: Units.UnitAtom) =
            match a with
            | Units.UName s -> s
            | Units.UVar s -> "'" + this.Name(Name.ofString s)
            | Units.UMeta c -> numbered unitCells "?u" c.UId

        let exp (r: Units.Rational) =
            if r.Den.IsOne then string r.Num else $"%O{r.Num}/%O{r.Den}"

        u.Exps
        |> Seq.map (fun kv -> atom kv.Key + "^" + exp kv.Value)
        |> Seq.sort
        |> fun parts -> "[" + String.Join(" ", parts) + "]"

    /// A type, solved variables followed:
    ///
    /// - `name` for a constructor without arguments or a type variable, and
    ///   `(name arg...)` with them.
    /// - `(ARROW arg... ret)` for a function, ARROW as `Arrow` writes it.
    /// - `(Tuple t...)`, `(assoc Trait name implementor)`, and `(num carrier
    ///   unit)` for a number with a unit; with the unit 1, the carrier.
    /// - `?K` for an unsolved variable, K by first appearance in the file.
    member this.Type(t: TypedAST.HMType) : string =
        let all (ts: TypedAST.HMType list) = ts |> List.map (fun t -> " " + this.Type t) |> String.concat ""

        match t with
        | TypedAST.TMeta { Value = Some inner } -> this.Type inner
        | TypedAST.TMeta m -> numbered metas "?" m.Id
        | TypedAST.TCon(n, []) -> this.Name n
        | TypedAST.TCon(n, args) -> $"(%s{this.Name n}%s{all args})"
        | TypedAST.TFun(args, ret, eff) -> $"(%s{this.Arrow eff}%s{all (args @ [ ret ])})"
        | TypedAST.TTuple args -> $"(Tuple%s{all args})"
        | TypedAST.TVar n -> this.Name n
        | TypedAST.TAssoc(tr, a, impl) -> $"(assoc %s{this.Name tr} %s{this.Name a} %s{this.Type impl})"
        // A unit solved to 1 is no unit, as `tnum` makes it: which of the
        // two a type holds depends on when it was last pruned.
        | TypedAST.TNum(carrier, u) when Units.isOne (Units.prune u) -> this.Type carrier
        | TypedAST.TNum(carrier, u) -> $"(num %s{this.Type carrier} %s{this.Unit u})"

    /// The text of `v` if it is a leaf.
    member this.Leaf (plain: bool) (v: obj) : string option =
        match v with
        | null -> Some "None"
        | :? string as s -> Some(quoted s)
        | :? bool as b -> Some(if b then "#t" else "#f")
        | :? int as i -> Some(if plain then string i else this.Name(LanguagePrimitives.Int32WithMeasure i))
        | :? int64 as i -> Some(string i)
        | :? char as c -> Some $"#\\%d{int c}"
        | :? Range as r -> Some(this.Range r)
        | :? Numerics.BigInteger as i -> Some(string i)
        | :? TypedAST.HMType as t when not opts.Raw -> Some(this.Type t)
        | :? TypedAST.Effect as e when not opts.Raw -> Some(this.Arrow e)
        | :? Units.UnitTerm as u when not opts.Raw -> Some(this.Unit u)
        | _ ->
            match shapeOf (v.GetType()) with
            | SItems _
            | SEnum
            | SMap _ -> if Seq.isEmpty (v :?> Collections.IEnumerable |> Seq.cast<obj>) then Some "[]" else None
            | SUnion(tag, cases) ->
                let name, _, read = cases[tag v]
                if read v |> Array.isEmpty then Some name else None
            | SOther name -> Some $"?%s{name}"
            | SLazy _
            | STuple _
            | SRecord _ -> None

    member this.Write (depth: int) (prefix: string) (v: obj) = this.WritePlain depth prefix false v

    /// `plain`: `v` is a number, or a list or a tuple of numbers.
    member this.WritePlain (depth: int) (prefix: string) (plain: bool) (v: obj) =
        let indent = String(' ', depth * 2)

        match this.Leaf plain v with
        | Some text -> out.WriteLine(indent + prefix + text)
        | None ->
            // Leaf fields on the line, the others below it.
            let nodeAt (depth: int) (prefix: string) (head: string) (fields: (string * bool * obj) seq) =
                let indent = String(' ', depth * 2)
                let line = StringBuilder(indent + prefix + head)
                let rest = ResizeArray()

                for label, plain, f in fields do
                    // Raw, the fields keep their order: once one is below
                    // the line, so is each after it, a leaf too.
                    match this.Leaf plain f with
                    | Some l when not (opts.Raw && rest.Count > 0) -> line.Append(' ').Append(label).Append(l) |> ignore
                    | _ -> rest.Add((label, plain, f))

                out.WriteLine(line.ToString())

                for label, plain, f in rest do
                    this.WritePlain (depth + 1) label plain f

            let node = nodeAt depth prefix

            let items (v: obj) = v :?> Collections.IEnumerable |> Seq.cast<obj>

            match shapeOf (v.GetType()) with
            | SItems head -> node head (items v |> Seq.map (fun x -> "", plain, x))
            // A map of numbers: its keys are not, and its values are.
            | SMap entry when plain ->
                out.WriteLine(indent + prefix + "Map")

                for kv in items v do
                    let pair = entry kv :?> System.Tuple<obj, obj>
                    nodeAt (depth + 1) "" "Tuple" [ "", false, pair.Item1; "", true, pair.Item2 ]
            | SMap entry -> node "Map" (items v |> Seq.map (fun kv -> "", false, entry kv))
            | SLazy force -> this.WritePlain depth prefix plain (force v)
            | STuple read -> node "Tuple" (read v |> Seq.map (fun x -> "", plain, x))
            | SRecord(labels, plains, read) -> node "{}" (Seq.mapi (fun i x -> labels[i], plains[i], indexedNames labels[i] x) (read v))
            | SUnion(tag, cases) ->
                let name, plain, read = cases[tag v]
                node name (Seq.mapi (fun i x -> "", plain[i], x) (read v))
            | SEnum -> node "Items" (items v |> Seq.map (fun x -> "", plain, pairOf x))
            | SOther _ -> ()

/// Runs `work` in a new compilation, with the compiler's assembly where a
/// built tree has it.
let private inCompilation (work: unit -> unit) =
    Compilation.inNew (fun () ->
        Paths.compilerAssembly.Value <- Path.Combine(Paths.root, "bin", "compiler", "Bjolang.dll")
        work ())

/// Parses each file with its imports, as the compiler does, and writes the
/// module `Pipeline.loadModuleGraph` returns for it, without the
/// declarations its imports carry in, as `Dumper` writes it.
///
/// A file whose imports are not built fails, and is written `ERROR`.
///
/// `transform` is applied to every declaration `loadModuleGraph` returns,
/// before the file's own module is picked out: `id` for the parse, the
/// passes after it for `normalize`.
let private parsed (transform: Decl list -> Decl list) (out: TextWriter) (paths: string list) =
    for path in paths do
        out.WriteLine("== " + path)
        let key = Naming.moduleKeyOfPath (Path.GetFullPath path)
        let dumper = Dumper(out, key, { Raw = false })

        try
            inCompilation (fun () ->
                let decls, _, _, _, _, _, _, _, _, _, _ = Pipeline.loadModuleGraph path
                let decls = transform decls

                // The file's own module. The others are the declarations its
                // imports carry in.
                match decls |> List.tryFind (function DModule(n, _, _) -> Name.text n = key | _ -> false) with
                | Some d -> dumper.Write 0 "" (box d)
                | None -> out.WriteLine("NO MODULE " + key))
        with e ->
            let first = e.Message.Split('\n')[0]
            out.WriteLine("ERROR " + first)

/// What each file's imports carry into its compilation, which bjoc takes
/// from here until it loads imports itself.
///
/// The declarations are what `Pipeline.loadModuleGraph` returns besides the
/// file's own module, after the passes the compiler runs over the whole list
/// (`Normalize`, then `LetRecify`): the modules of the imports and what they
/// carry. Most files share most of them, so each distinct one is written
/// once in the run, raw, as `Dumper` writes it, after a line `=== D N`, before
/// the first file that has it. For each file, after `== path`:
///
/// - `DECLS`, then the numbers of its declarations in order, `*` for the
///   file's own module.
/// - `FACTS`, then what the imports say about their exports beyond the
///   declarations, which `Pipeline.runFrontend` puts in the start
///   environment's registry, a line each, where `NAME MODULE ORIGINAL` is a
///   name and the module and name it was defined as:
///   - `BLOCKING NAME MODULE ORIGINAL`: a call parks a thread.
///   - `WAITING NAME MODULE ORIGINAL`: a call waits for another thread.
///   - `RAISING NAME MODULE ORIGINAL TYPE...`: a call can raise those.
///   - `RUNTIME MODULE ORIGINAL I=VAR...`: the type parameters the function
///     uses at run time.
///   - `ELSEWHERE MODULE ORIGINAL I...`: the parameters it runs on another
///     thread.
///   - `DOUBLE NAME MODULE ORIGINAL`: written with `defbjouble`.
///   - `BODY NAME MODULE INLINE PARAMS KEYWORDS QUALIFICATION`: a constrained
///     or published body, by the name its module published it under, sorted
///     by name. `INLINE` is `#t` or `#f`; the lists are `-` when empty, and
///     otherwise joined by `,`, a qualification's entries as `from=to`. Its
///     body follows raw, each line indented two spaces, then each keyword's
///     default after a line `  DEFAULT KEYWORD`.
///   - `TRAIT-ORIGIN MODULE TRAIT ORIGIN`: a trait `MODULE` re-exported, and
///     the module that declared it.
///
/// A file whose imports are not built is written `ERROR`.
let private imports (out: TextWriter) (paths: string list) =
    let seen = Dictionary<string, int>()

    for path in paths do
        let key = Naming.moduleKeyOfPath (Path.GetFullPath path)

        let text (v: obj) =
            use w = new StringWriter()
            w.NewLine <- "\n"
            Dumper(w, key, { Raw = true }).Write 0 "" v
            w.ToString()

        try
            inCompilation (fun () ->
                let decls, _, blocking, waiting, raising, runTime, elsewhere, doubles, bodies, traitOrigins, _ =
                    Pipeline.loadModuleGraph path

                let decls = Normalize.normalizeModuleWith Prelude.builtinNames decls |> LetRecify.letrecifyModule

                let numbers =
                    decls
                    |> List.map (function
                        | DModule(n, _, _) when Name.text n = key -> "*"
                        | d ->
                            let t = text (box d)

                            match seen.TryGetValue t with
                            | true, n -> string n
                            | _ ->
                                let n = seen.Count + 1
                                seen[t] <- n
                                out.WriteLine $"=== D %d{n}"
                                out.Write t
                                string n)

                out.WriteLine("== " + path)
                out.WriteLine("DECLS " + String.Join(" ", numbers))
                out.WriteLine "FACTS"
                let n (x: Name) = Name.text x
                let origin (name: Name, (m: string, o: Name)) = $"%s{n name} %s{m} %s{n o}"
                let line (parts: string seq) = out.WriteLine(String.Join(" ", parts))

                for b in blocking do
                    line [ "BLOCKING"; origin b ]

                for w in waiting do
                    line [ "WAITING"; origin w ]

                for (o, types) in raising do
                    line ([ "RAISING"; origin o ] @ types)

                for KeyValue((m, o), ps) in runTime do
                    line ([ "RUNTIME"; m; n o ] @ [ for i, v in ps -> $"%d{i}=%s{n v}" ])

                for KeyValue((m, o), ps) in elsewhere do
                    line ([ "ELSEWHERE"; m; n o ] @ List.map string ps)

                for d in doubles do
                    line [ "DOUBLE"; origin d ]

                let joined (xs: string list) = if xs.IsEmpty then "-" else String.Join(",", xs)

                let indented (v: obj) =
                    for l in (text v).TrimEnd('\n').Split('\n') do
                        out.WriteLine("  " + l)

                for (name, tpl) in bodies |> Map.toList |> List.sortBy (fun (k, _) -> n k) do
                    let qualification =
                        tpl.Qualification |> Map.toList |> List.map (fun (k, v) -> $"%s{n k}={n v}") |> List.sort

                    line
                        [ "BODY"
                          n name
                          tpl.OriginModule
                          (if tpl.Inline then "#t" else "#f")
                          joined (List.map n tpl.Params)
                          joined (List.map n tpl.Keywords)
                          joined qualification ]

                    indented (box tpl.Body.Value)

                    for k, d in List.zip tpl.Keywords tpl.Defaults.Value do
                        out.WriteLine("  DEFAULT " + n k)
                        indented (box d)

                for (m, t, origin) in traitOrigins |> List.sortBy (fun (m, t, o) -> m, n t, o) do
                    line [ "TRAIT-ORIGIN"; m; n t; origin ])
        with e ->
            out.WriteLine("== " + path)
            out.WriteLine("ERROR " + e.Message.Split('\n')[0])

/// The diagnostics collected in this compilation. The store is private to
/// `Diagnostics`, so it is read by reflection.
let private allDiagnostics () : Diagnostics.Diagnostic list =
    let diagnostics = typeof<Diagnostics.Diagnostic>.DeclaringType
    let flags = BindingFlags.Static ||| BindingFlags.NonPublic ||| BindingFlags.Public

    let store =
        match diagnostics.GetProperty("collected", flags) with
        | null -> diagnostics.GetField("collected", flags).GetValue null
        | p -> p.GetValue null

    let current = store.GetType().GetProperty("Current").GetValue store :?> Collections.IEnumerable
    List.ofSeq (Seq.cast<Diagnostics.Diagnostic> current)

/// The diagnostics collected since the first `skip`, as `(isError, message)`.
let private collectedSince (skip: int) : (bool * string) list =
    [ for d in allDiagnostics () -> d.Severity = Diagnostics.Error, d.Message ]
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

/// The names a typed declaration binds at the top of its module.
let rec private boundBy (d: TypedAST.TDecl) : Name list =
    match d with
    | TypedAST.TDef(n, _, _, _)
    | TypedAST.TDefMutable(n, _, _, _)
    | TypedAST.TDefun(n, _, _, _, _, _, _, _, _)
    | TypedAST.TExtern(n, _, _, _) -> [ n ]
    | TypedAST.TDefTuple(ns, _, _, _) -> ns
    | TypedAST.TDefPattern(_, _, bound, _) -> List.map fst bound
    | _ -> []

/// A scheme as `typed` writes it after a name: `[vars] constraints type`.
let private schemeText (dumper: Dumper) (TypedAST.Scheme(vars, constraints, t)) =
    let pins (ps: (Name * TypedAST.HMType) list) =
        ps |> List.map (fun (p, t) -> $" #:%s{dumper.Name p} %s{dumper.Type t}") |> String.concat ""

    let cs =
        constraints
        |> List.map (fun c -> $"(%s{dumper.Name c.TraitName} %s{dumper.Type c.TargetType}%s{pins c.Pins}) ")
        |> String.concat ""

    let vs = vars |> List.map dumper.Name |> String.concat " "
    $"[%s{vs}] %s{cs}%s{dumper.Type t}"

/// Type checks each file as the compiler does, and writes, after `== path`:
///
/// - `TYPED`, then the file's own module as `Inference.checkProgram` returns
///   it, before the checks it runs on the whole program afterwards, as
///   `Dumper` writes it. A declaration that failed to check is not in it.
/// - `SCHEMES`, then a line `name: [vars] constraints type` for each name the
///   module binds at the top, from the environment the check left. A
///   constraint is `(Trait type pin...)`. A name the environment does not
///   have is written `name: NONE`.
/// - `DIAGNOSTICS`, then each diagnostic the compilation made, through the
///   checks after the type check: `ERROR` or `WARN`, the phase in brackets,
///   and the message's first line.
///
/// The type check is `Pipeline.runFrontend` without code generation, watched
/// through `Inference.observe`. A file the frontend stops before the type
/// check has no `TYPED` and `SCHEMES`. A file whose imports are not built is
/// written `ERROR`.
let private typed (out: TextWriter) (paths: string list) =
    let firstLine (m: string) = m.Split('\n')[0]

    for path in paths do
        out.WriteLine("== " + path)
        let key = Naming.moduleKeyOfPath (Path.GetFullPath path)
        let dumper = Dumper(out, key, { Raw = false })

        try
            inCompilation (fun () ->
                Inference.observe.Value <-
                    Some(fun env decls ->
                        let own =
                            decls
                            |> List.tryPick (function
                                | TypedAST.TModule(n, inner, _) as d when Name.text n = key -> Some(d, inner)
                                | _ -> None)

                        match own with
                        | None -> out.WriteLine("NO MODULE " + key)
                        | Some(d, inner) ->
                            out.WriteLine "TYPED"
                            dumper.Write 0 "" (box d)
                            out.WriteLine "SCHEMES"

                            for n in List.collect boundBy inner do
                                match NameMap.tryFind n env.Bindings with
                                | None -> out.WriteLine $"%s{dumper.Name n}: NONE"
                                | Some b -> out.WriteLine $"%s{dumper.Name n}: %s{schemeText dumper b.Scheme}")

                Pipeline.runFrontend false path |> ignore
                out.WriteLine "DIAGNOSTICS"

                for d in allDiagnostics () do
                    let severity = if d.Severity = Diagnostics.Error then "ERROR" else "WARN"
                    out.WriteLine $"%s{severity} [%s{d.Phase}] %s{firstLine d.Message}")
        with e ->
            out.WriteLine("ERROR " + firstLine e.Message)

/// What `Pipeline.runFrontend` has before its type check: the file's
/// declarations, normalized and letrecified, the environment it checks them
/// in, the dependencies' constrained bodies, the traits a dependency
/// re-exported, and the declarations as parsed. Inside `inCompilation`.
let private loadedStartOf graph =
    let parsed, _, importedBlocking, importedWaiting, importedRaising, importedRunTime, importedElsewhere, importedDoubles, importedBodies, reExportedTraits, _ =
        graph

    let decls = Normalize.normalizeModuleWith Prelude.builtinNames parsed |> LetRecify.letrecifyModule

    let importOrigins =
        typeof<Pipeline.LoadedModule>.DeclaringType.GetMethod("importOrigins", BindingFlags.Static ||| BindingFlags.NonPublic)

    let origins = importOrigins.Invoke(null, [| box parsed |]) :?> Map<Name, string * Name>

    let stillBound (name: Name, origin: string * Name) =
        match Map.tryFind name origins with
        | Some bound -> bound = origin
        | None -> true

    let importedDoublePairs =
        importedDoubles
        |> Seq.filter stillBound
        |> Seq.map (fun (name, _) -> name, Naming.suspendingCopyOf name)
        |> Map.ofSeq

    let start =
        { Prelude.prelude with
            Registry =
                { Prelude.prelude.Registry with
                    DoubleDefs =
                        importedDoublePairs
                        |> Map.fold (fun acc k v -> Map.add k v acc) Prelude.prelude.Registry.DoubleDefs
                    BlockingNames =
                        importedBlocking
                        |> Set.filter stillBound
                        |> Set.map fst
                        |> Set.union Prelude.prelude.Registry.BlockingNames
                    WaitingNames =
                        importedWaiting
                        |> Set.filter stillBound
                        |> Set.map fst
                        |> Set.union Prelude.prelude.Registry.WaitingNames
                    RaisingNames =
                        importedRaising
                        |> List.filter (fst >> stillBound)
                        |> List.map (fun ((name, _), types) -> name, types)
                        |> Map.ofList
                    RunTimeTypeParams = importedRunTime
                    ElsewhereParams = importedElsewhere } }

    decls, start, importedBodies, reExportedTraits, parsed

let private loadedStart (path: string) = loadedStartOf (Pipeline.loadModuleGraph path)

/// Runs trait inlining on each file as `Pipeline.runFrontend` does, after
/// `EraseUnits`, `VectorMarks` and `SpawnSplit`, without `Monomorphise` and
/// without the checks that only report. Writes, after `== path`:
///
/// - `INLINED`, then the file's own module as `TraitInline.run` returns it,
///   as `typed` writes `TYPED`.
/// - `PUBLISHED`, then each name of the module whose body
///   `TraitInline.publishBodies` published, sorted.
/// - `DIAGNOSTICS`, as `typed` writes them.
///
/// A file whose check made an error, or that did not load, has `NOT CHECKED`
/// in place of the first two.
///
/// With `onlyPasses`, writes `PASSED` and the own module after `SpawnSplit`
/// in place of `INLINED` and `PUBLISHED`, and does not inline.
///
/// `stage` is `inline`, or:
/// - `fuse`: also runs `SeqFusion.run` on the inlined program, as
///   `runFrontend` does when optimizing, and writes `FUSED` in place of
///   `INLINED`.
/// - `simplify`: also runs `Simplify.run` and `Simplify.markYieldFlags`
///   after `SeqFusion`, and writes `SIMPLIFIED` in place of `INLINED`.
let private inlined (out: TextWriter) (onlyPasses: bool) (stage: string) (paths: string list) =
    let firstLine (m: string) = m.Split('\n')[0]
    let pipeline = typeof<Pipeline.LoadedModule>.DeclaringType
    let flags = BindingFlags.Static ||| BindingFlags.NonPublic
    let moduleOfName = pipeline.GetMethod("moduleOfName", flags)
    let qualifyInlineTemplates = pipeline.GetMethod("qualifyInlineTemplates", flags)
    let checkEntryPoint = pipeline.GetMethod("checkEntryPoint", flags)

    for path in paths do
        out.WriteLine("== " + path)
        let key = Naming.moduleKeyOfPath (Path.GetFullPath path)
        let dumper = Dumper(out, key, { Raw = false })

        try
            inCompilation (fun () ->
                // What the load raises is recorded as `runFrontend` records
                // it.
                let recording f =
                    try
                        Some(f ())
                    with ex when Diagnostics.isDiagnostic ex ->
                        Diagnostics.record (Diagnostics.ofException "frontend" None ex)
                        None

                // As `runFrontend`: what a step raises is recorded, the
                // module is warned about before any pass rewrites it, and an
                // error so far stops it before the type check.
                let loaded =
                    recording (fun () -> Pipeline.loadModuleGraph path)
                    |> Option.bind (fun graph ->
                        let parsed, _, _, _, _, _, _, _, _, _, docEntries = graph

                        match List.tryLast parsed with
                        | Some(DModule(_, inner, _)) when not (Diagnostics.hasErrors ()) ->
                            recording (fun () ->
                                Unused.rejectNames inner
                                Unused.warn true inner)
                            |> ignore
                        | _ -> ()

                        if Diagnostics.hasErrors () then None else recording (fun () -> loadedStartOf graph, docEntries))

                match loaded with
                | None -> out.WriteLine "NOT CHECKED"
                | Some((decls, start, importedBodies, reExportedTraits, parsed), docEntries) ->
                    let checkedProgram = recording (fun () -> Inference.checkProgram start decls)

                    // As `runFrontend`: the checks that only report run on
                    // the program as written, whatever the type check found,
                    // and an error so far stops it before `Monomorphise`. A
                    // raise from the entry point's check stops the rest.
                    match checkedProgram with
                    | Some(env, typedAst) ->
                        recording (fun () ->
                            try
                                checkEntryPoint.Invoke(null, [| box env; box parsed |]) |> ignore
                            with :? TargetInvocationException as e ->
                                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw())
                        |> Option.iter (fun () ->
                            MustUse.run env.Registry typedAst
                            Exhaustiveness.run env.Registry typedAst
                            HoistCheck.run env.Registry env.Bindings typedAst
                            RaiseGraph.checkedDecls.Value <- typedAst

                            match List.tryLast parsed with
                            | Some(DModule(moduleKey, mainDecls, _)) ->
                                let raised =
                                    if docEntries.IsEmpty then Map.empty else RaiseGraph.bySourceName env.Registry typedAst

                                Docs.check env (Name.text moduleKey) mainDecls docEntries raised
                            | _ -> ()

                            for name, err, set, r in RaiseGraph.mixedFunctions env.Registry typedAst do
                                if not (Map.containsKey (Name.ofString name) env.DeprecatedNames) then
                                    let types = set |> Map.toList |> List.map fst |> String.concat ", "
                                    let first = set |> Map.toList |> List.head |> snd
                                    let errName = DotNetInterop.showType err

                                    Diagnostics.warn
                                        $"%s{name} at %s{Lexer.formatPos r} returns a failure as an Err of %s{errName}, and raises %s{types}, which that Err holds, as well: by %s{RaiseGraph.pathText first}. Return it in the Err, or rescue it in %s{name}.")
                    | None -> ()

                    match checkedProgram with
                    | _ when Diagnostics.hasErrors () -> out.WriteLine "NOT CHECKED"
                    | None -> out.WriteLine "NOT CHECKED"
                    | Some(env, typedAst) ->
                        // As `runFrontend` adds them after the check.
                        let env =
                            { env with
                                Registry =
                                    { env.Registry with
                                        ConstrainedBodies =
                                            importedBodies
                                            |> Map.fold (fun acc k v -> Map.add k v acc) env.Registry.ConstrainedBodies
                                        TraitOrigins =
                                            reExportedTraits
                                            |> List.fold
                                                (fun acc (facade, traitName, origin) ->
                                                    if Map.tryFind traitName acc = Some facade then
                                                        Map.add traitName origin acc
                                                    else
                                                        acc)
                                                env.Registry.TraitOrigins } }

                        let moduleOf = moduleOfName.Invoke(null, [| box typedAst |]) :?> Map<Name, string * Name>
                        let env = qualifyInlineTemplates.Invoke(null, [| box moduleOf; box env |]) :?> TypedAST.Env

                        // The copies of the constrained generics, as
                        // `runFrontend` makes them when it optimizes. Not for
                        // `passes`. `checkedEnv` is what `PUBLISHED` is
                        // compared against.
                        let checkedEnv = env

                        let env, typedAst =
                            if onlyPasses then env, typedAst else Monomorphise.run true env moduleOf decls typedAst

                        let typedAst = EraseUnits.run typedAst
                        let typedAst = VectorMarks.run env typedAst
                        let typedAst = SpawnSplit.run typedAst

                        let ownOf (decls: TypedAST.TDecl list) =
                            decls
                            |> List.tryPick (function
                                | TypedAST.TModule(n, _, _) as d when Name.text n = key -> Some d
                                | _ -> None)

                        if onlyPasses then
                            match ownOf typedAst with
                            | None -> out.WriteLine("NO MODULE " + key)
                            | Some d ->
                                out.WriteLine "PASSED"
                                dumper.Write 0 "" (box d)
                        else
                            let published = TraitInline.publishBodies env moduleOf decls typedAst
                            let result = TraitInline.run true published moduleOf typedAst
                            let result = if stage <> "inline" then SeqFusion.run result else result

                            let result =
                                if stage = "simplify" || stage = "lower" || stage = "loop" || stage = "doubles" || stage = "checks" || stage = "rename" || stage = "copies" then
                                    Simplify.run published result |> Simplify.markYieldFlags
                                else
                                    result

                            // Lowering raises where no dictionary can be
                            // built: the message stands for the module.
                            let result =
                                if stage = "lower" || stage = "loop" || stage = "doubles" || stage = "checks" || stage = "rename" || stage = "copies" then
                                    try
                                        Lowering.lowerProgram published result
                                    with ex ->
                                        out.WriteLine("LOWER FAILED " + ex.Message)
                                        []
                                else
                                    result

                            // Loop lowering, then its checks, as
                            // `runFrontend` runs them.
                            let result =
                                if stage = "loop" || stage = "doubles" || stage = "checks" || stage = "rename" || stage = "copies" then
                                    let loops = LoopLowering.lowerProgram result

                                    try
                                        LoopLowering.assertLoopsPromoted loops
                                        LoopLowering.checkEscapesFromFunctions loops
                                        loops
                                    with ex ->
                                        out.WriteLine("LOOP FAILED " + ex.Message)
                                        []
                                else
                                    result

                            // The copy of each double a call means, then the
                            // inferred copies that never suspend dropped.
                            let result, idle =
                                if stage = "doubles" || stage = "checks" || stage = "rename" || stage = "copies" then
                                    EffectGraph.selectDoubles published.Registry result
                                    |> EffectGraph.pruneIdleCopies published.Registry
                                else
                                    result, Set.empty

                            // The checks that only report, on the registry
                            // without the idle copies, as `runFrontend` runs
                            // them.
                            let reg =
                                let reg = published.Registry

                                if idle.IsEmpty then
                                    reg
                                else
                                    { reg with
                                        DoubleDefs = reg.DoubleDefs |> Map.filter (fun _ copy -> not (Set.contains copy idle))
                                        GeneratedCopies = Set.difference reg.GeneratedCopies idle
                                        InferredCopies = Set.difference reg.InferredCopies idle }

                            let renaming = stage = "rename" || stage = "copies"

                            if stage = "checks" || renaming then
                                ColourCheck.run reg result
                                SpanCheck.run reg result
                                ClrConstraints.run reg result
                                ClrConstraints.checkUndecided reg result
                                EffectGraph.lint reg result
                                EffectGraph.checkInitialisers reg result

                            // The passes `runFrontend` runs for code
                            // generation: the span owners kept alive, local
                            // function promotion, the renaming of locals
                            // apart, then copy propagation.
                            let result =
                                if renaming then
                                    SpanCheck.keepSpanOwners reg result
                                    |> LocalFunPromotion.run
                                    |> AlphaRename.uniquifyProgram Prelude.builtinNames
                                else
                                    result

                            let result =
                                if stage = "copies" then
                                    Simplify.propagateCopies { published with Registry = reg } result
                                else
                                    result

                            match ownOf result with
                            | None -> out.WriteLine("NO MODULE " + key)
                            | Some d ->
                                out.WriteLine(
                                    match stage with
                                    | "fuse" -> "FUSED"
                                    | "simplify" -> "SIMPLIFIED"
                                    | "lower" -> "LOWERED"
                                    | "loop" -> "LOOPED"
                                    | "doubles" -> "DOUBLED"
                                    | "checks" -> "CHECKED"
                                    | "rename" -> "RENAMED"
                                    | "copies" -> "PROPAGATED"
                                    | _ -> "INLINED"
                                )
                                dumper.Write 0 "" (box d)

                            if stage = "doubles" || stage = "checks" || stage = "rename" || stage = "copies" then
                                out.WriteLine "IDLE"

                                for n in idle |> Seq.map dumper.Name |> Seq.sort do
                                    out.WriteLine n

                            out.WriteLine "PUBLISHED"

                            for n in
                                published.Registry.ConstrainedBodies
                                |> Map.toList
                                |> List.filter (fun (n, _) -> not (Map.containsKey n checkedEnv.Registry.ConstrainedBodies))
                                |> List.map (fst >> dumper.Name)
                                |> List.sort do
                                out.WriteLine n

                out.WriteLine "DIAGNOSTICS"

                for d in allDiagnostics () do
                    let severity = if d.Severity = Diagnostics.Error then "ERROR" else "WARN"
                    out.WriteLine $"%s{severity} [%s{d.Phase}] %s{firstLine d.Message}")
        with e ->
            out.WriteLine("ERROR " + firstLine e.Message)

/// The environment `Pipeline.runFrontend` would check the file's own module
/// in: its start environment, the imports' facts in its registry as
/// `runFrontend` puts them, after `Inference.checkProgram` of the
/// declarations the imports carry, raw. What bjoc starts the check of a
/// file's own module from until it checks imports itself.
///
/// Answers the module's key, that environment, and the own module,
/// normalized and letrecified as `runFrontend` checks it. Inside
/// `inCompilation`.
let private checkedStartEnvAndModule (path: string) =
    let key = Naming.moduleKeyOfPath (Path.GetFullPath path)

    (
        let decls, start, _, _, _ = loadedStart path

        let imported =
            decls |> List.filter (function DModule(n, _, _) -> Name.text n <> key | _ -> true)

        let env, _ = Inference.checkProgram start imported
        let own = decls |> List.filter (function DModule(n, _, _) -> Name.text n = key | _ -> false)
        key, env, own)

/// `checkedStartEnvAndModule` without the module.
let private checkedStartEnv (path: string) =
    let key, env, _ = checkedStartEnvAndModule path
    key, env

/// For each file, the least time of `runs` checks of its own module in its
/// start environment, and the total: `Inference.checkProgram` alone, which
/// is what a profile of the checker should see.
let private benchCheck (runs: int) (paths: string list) =
    let mutable total = 0.0

    for path in paths do
        let mutable best = System.Double.MaxValue

        for _ in 1..runs do
            inCompilation (fun () ->
                let _, env, own = checkedStartEnvAndModule path
                let sw = Stopwatch.StartNew()

                try
                    Inference.checkProgram env own |> ignore
                with _ -> ()

                best <- min best sw.Elapsed.TotalMilliseconds)

        total <- total + best
        printfn "%8.2f ms  %s" best path

    printfn "%8.2f ms  total" total

let private startEnv (out: TextWriter) (path: string) =
    inCompilation (fun () ->
        let key, env = checkedStartEnv path
        Dumper(out, key, { Raw = true }).Write 0 "" (box env))

/// The start environment as lines, sorted, each written with names of its
/// own: what bjoc's reading of `start-env` is checked against. An inline
/// body is not written, only that it is there.
let private envSummary (out: TextWriter) (path: string) =
    inCompilation (fun () ->
        let _, env = checkedStartEnv path
        let lines = ResizeArray<string>()
        let line (f: Dumper -> string) = lines.Add(f (Dumper(out, "", { Raw = false })))
        let nt (n: Name) = Name.text n
        let names (d: Dumper) (ns: Name list) = ns |> List.map d.Name |> String.concat " "
        let texts (ss: string list) = String.concat " " ss
        let constr (d: Dumper) (c: TypedAST.TraitConstraint) =
            let pins = c.Pins |> List.map (fun (p, t) -> $" #:%s{d.Name p} %s{d.Type t}") |> String.concat ""
            $"(%s{d.Name c.TraitName} %s{d.Type c.TargetType}%s{pins})"
        let constrs d cs = cs |> List.map (constr d) |> String.concat " "
        let opt f o = match o with Some x -> f x | None -> "-"
        let binding tag (n: Name) (b: TypedAST.Binding) =
            line (fun d -> $"""%s{tag} %s{nt n}: %s{schemeText d b.Scheme}%s{if b.IsMutable then " mutable" else ""}""")
        let funMeta tag (n: Name) (m: TypedAST.FunMeta) =
            line (fun d ->
                let kws = m.KeywordParams |> List.map (fun (k, t) -> $" %s{nt k}:%s{d.Type t}") |> String.concat ""
                $"%s{tag} %s{nt n}: %d{m.MandatoryCount}%s{kws} | %s{opt d.Type m.RestParam}")
        let target (d: Dumper) (t: TypedAST.ImplTarget) =
            $"""%s{nt t.Ctor} %s{t.Key} via %s{opt d.Type t.Via} [%s{t.FixedPrefix |> List.map d.Type |> String.concat " "}] %d{t.HoleArity} %s{constrs d t.Constraints}"""
        let alias (a: Ast.ImportAlias) =
            $"%s{a.OriginModule} %s{nt a.OriginalName} %A{a.Kind} %b{a.IsMethod} %b{a.IsMutable}"

        for n, b in NameMap.toList env.Bindings do binding "B" n b
        for n, b in NameMap.toList env.Resolved do binding "R" n b
        for n, m in NameMap.toList env.FunMetas do funMeta "F" n m
        for n, m in NameMap.toList env.ResolvedFunMetas do funMeta "RF" n m
        for n in env.TraitMethodNames do line (fun _ -> $"trait-method-name %s{nt n}")
        for KeyValue(n, s) in env.DeprecatedNames do line (fun _ -> $"deprecated %s{nt n} %s{s}")
        line (fun _ -> $"module %s{env.CurrentModule}")
        let r = env.Registry
        for n in r.LocalTypes do line (fun _ -> $"local-type %s{nt n}")
        for KeyValue(n, info) in r.Traits do
            line (fun d ->
                let dyn = match info.DynSafe with Ok () -> "dyn" | Error e -> $"no-dyn %s{e}"
                $"trait %s{nt n} %s{nt info.ImplementorVar} [%s{names d info.AssociatedTypes}] %A{info.Kind} %d{info.HoleArity} %s{dyn} clr %s{opt (fun (c: TypedAST.ClrConstraintInfo) -> c.InterfaceName) info.ClrConstraint} super %s{constrs d info.Superclasses}")
            for KeyValue(m, t) in info.Signatures do line (fun d -> $"trait-sig %s{nt n} %s{nt m}: %s{d.Type t}")
            for KeyValue(m, _) in info.Templates do line (fun _ -> $"trait-template %s{nt n} %s{nt m}")
            for KeyValue(m, _) in info.Defaults do line (fun _ -> $"trait-default %s{nt n} %s{nt m}")
            for KeyValue(m, cs) in info.MemberWheres do line (fun d -> $"trait-where %s{nt n} %s{nt m}: %s{constrs d cs}")
        for KeyValue(m, t) in r.TraitMethods do line (fun _ -> $"trait-method %s{nt m} %s{nt t}")
        for k, (t, assocs) in ChampMap.toList r.Implementations do
            line (fun d ->
                let a = assocs |> Map.toList |> List.sortWith (fun (x, _) (y, _) -> String.CompareOrdinal(nt x, nt y)) |> List.map (fun (n, t) -> $" %s{nt n}=%s{d.Type t}") |> String.concat ""
                $"impl %s{nt k.Trait} %s{k.Key}: %s{d.Type t}%s{a}")
        for k, t in ChampMap.toList r.ImplTargets do line (fun d -> $"target %s{nt k.Trait} %s{k.Key}: %s{target d t}")
        for k, keys in ChampMap.toList r.ImplsByHead do line (fun _ -> $"by-head %s{nt k.Trait} %s{nt k.Head}: %s{texts keys}")
        for KeyValue(n, t) in r.BlanketImpls do line (fun d -> $"blanket %s{nt n}: %s{target d t}")
        for KeyValue(n, m) in r.TraitOrigins do line (fun _ -> $"trait-origin %s{nt n} %s{m}")
        for n in r.LinkedTraits do line (fun _ -> $"linked %s{nt n}")
        for KeyValue(n, ds) in r.PendingImpls do line (fun _ -> $"pending %s{nt n} %d{List.length ds}")
        for k, tpl in ChampMap.toList r.InlineMethods do
            line (fun _ ->
                let q = tpl.Qualification |> Map.toList |> List.sortWith (fun (x, _) (y, _) -> String.CompareOrdinal(nt x, nt y)) |> List.map (fun (a, b) -> $" %s{nt a}=%s{nt b}") |> String.concat ""
                $"inline %s{nt k.Trait} %s{nt k.Method} %s{k.Key}: [%s{texts (List.map nt tpl.Params)}] [%s{texts (List.map nt tpl.Keywords)}] %d{List.length tpl.Defaults.Value} %s{tpl.OriginModule} %b{tpl.Inline} %b{tpl.Imported}%s{q}")
        for KeyValue(n, _) in r.ConstrainedBodies do line (fun _ -> $"constrained %s{nt n}")
        for n in r.InlineCopies do line (fun _ -> $"inline-copy %s{nt n}")
        for n in r.NotInlined do line (fun _ -> $"not-inlined %s{nt n}")
        for KeyValue(n, (vs, t)) in r.Aliases do line (fun d -> $"alias %s{nt n} [%s{names d vs}] %s{d.Type t}")
        for KeyValue(n, (vs, t)) in r.Newtypes do line (fun d -> $"newtype %s{nt n} [%s{names d vs}] %s{d.Type t}")
        for KeyValue(n, a) in r.ImportAliases do line (fun _ -> $"import-alias %s{nt n} %s{alias a}")
        for KeyValue(n, a) in r.TypeSpellings do line (fun _ -> $"type-spelling %s{nt n} %s{alias a}")
        for KeyValue(n, a) in r.TraitSpellings do line (fun _ -> $"trait-spelling %s{nt n} %s{alias a}")
        for KeyValue(n, ns) in r.CaseSpellings do line (fun _ -> $"case-spelling %s{nt n}: %s{texts (List.map nt ns)}")
        for KeyValue(n, (vs, fs)) in r.Records do
            line (fun d -> $"""record %s{nt n} [%s{names d vs}]%s{fs |> List.map (fun (f, t) -> $" %s{nt f}:%s{d.Type t}") |> String.concat ""}""")
        for KeyValue(n, ns) in r.RecordFields do line (fun _ -> $"record-field %s{nt n}: %s{texts (List.map nt ns)}")
        for KeyValue(n, ns) in r.MutableRecordFields do line (fun _ -> $"mutable-fields %s{nt n}: %s{texts (List.map nt ns)}")
        for KeyValue(n, (vs, cs)) in r.Unions do
            line (fun d ->
                let cases = cs |> List.map (fun (c, ts) -> let a = ts |> List.map d.Type |> String.concat " " in $" %s{nt c}(%s{a})") |> String.concat ""
                $"union %s{nt n} [%s{names d vs}]%s{cases}")
        for KeyValue(n, _) in r.ClrClasses do line (fun _ -> $"clr-class %s{nt n}")
        for KeyValue(n, e) in r.ClrExterns do
            line (fun d ->
                $"""extern %s{nt n} %s{nt e.Alias} %s{e.ClrType} %s{e.MemberName} %A{e.Kind} %b{e.IsInstance} %s{opt d.Type e.DeclaredType} [%s{texts e.Exceptions}] %b{e.IsAsync} %b{e.Uncancellable} %b{e.Cancellable} %b{e.IsBlocking} %b{e.UsesType} %b{e.IsCopy} %s{match e.Raises with Ast.Raises ss -> "raises " + texts ss | r -> sprintf "%A" r} %s{opt (fun ts -> ts |> List.map d.Type |> String.concat " ") e.GenericTypeArgs} [%s{e.DeclaringTypeArgs |> List.map d.Type |> String.concat " "}] %b{Option.isSome e.Outs} %d{List.length e.StringIns} %s{opt d.Type e.StringResult}""")
        for KeyValue(n, m) in r.ExternOrigins do line (fun _ -> $"extern-origin %s{nt n} %s{m}")
        for KeyValue(n, scopes) in r.OpaqueTypes do line (fun _ -> $"""opaque %s{nt n}: %s{scopes |> List.map (sprintf "%A") |> String.concat " "}""")
        for KeyValue(n, ss) in r.CarriedExceptions do line (fun _ -> $"carried %s{nt n}: %s{texts ss}")
        for KeyValue(n, m) in r.OpaqueCases do line (fun _ -> $"opaque-case %s{nt n} %s{nt m}")
        for n in r.BlockingNames do line (fun _ -> $"blocking %s{nt n}")
        for n in r.WaitingNames do line (fun _ -> $"waiting %s{nt n}")
        for KeyValue(n, ss) in r.RaisingNames do line (fun _ -> $"raising %s{nt n}: %s{texts ss}")
        for KeyValue((m, n), ps) in r.RunTimeTypeParams do
            line (fun _ -> $"""run-time %s{m} %s{nt n}:%s{ps |> List.map (fun (i, v) -> $" %d{i}=%s{nt v}") |> String.concat ""}""")
        for n in r.NonBlockingNames do line (fun _ -> $"non-blocking %s{nt n}")
        for KeyValue((m, n), ps) in r.ElsewhereParams do line (fun _ -> $"""elsewhere %s{m} %s{nt n}: %s{ps |> List.map string |> String.concat " "}""")
        for KeyValue(n, m) in r.DoubleDefs do line (fun _ -> $"double %s{nt n} %s{nt m}")
        for n in r.GeneratedCopies do line (fun _ -> $"generated-copy %s{nt n}")
        for n in r.InferredCopies do line (fun _ -> $"inferred-copy %s{nt n}")
        for n in r.ColourDeclared do line (fun _ -> $"colour-declared %s{nt n}")
        line (fun _ -> $"unit-module %s{r.UnitTable.Current}")

        for l in lines |> Seq.sortWith (fun a b -> String.CompareOrdinal(a, b)) do
            out.WriteLine l)

/// `text` with each gensym counter of an identifier renumbered, as the dump
/// comparison renumbers them: each `__N` is `__nK`, K by the order the
/// counters after the same text first appear. `loopcur__42__122` carries two.
///
/// The two compilers count gensyms per prefix, and the names of imported
/// modules leave the counters at different offsets, so only the order in
/// which the names appear can be compared.
let private renumberCounters (text: string) : string =
    let seen = Dictionary<string, Dictionary<string, int>>()
    let counter = Regex(@"__(\d+)(?!\d)")

    let renumber (token: string) =
        counter.Replace(
            token,
            MatchEvaluator(fun n ->
                let before = token.Substring(0, n.Index)

                let per =
                    match seen.TryGetValue before with
                    | true, p -> p
                    | _ ->
                        let p = Dictionary<string, int>()
                        seen[before] <- p
                        p

                let k =
                    match per.TryGetValue n.Groups[1].Value with
                    | true, k -> k
                    | _ ->
                        let k = per.Count + 1
                        per[n.Groups[1].Value] <- k
                        k

                $"__n%d{k}")
        )

    Regex.Replace(
        text,
        @"[A-Za-z_@][A-Za-z0-9_]*",
        MatchEvaluator(fun m -> if m.Value.Contains "__" then renumber m.Value else m.Value)
    )

/// Each file compiled as `bjo` compiles it, and the C# code generation
/// writes for it, its gensym counters renumbered (`renumberCounters`):
/// `CSHARP`, then the code. A file the front end stops, or whose check made
/// an error, is `NOT CHECKED`.
/// - A stale import is built to its `.dll`, by the backend `bjo` installs.
let private csharp (out: TextWriter) (paths: string list) =
    Build.installDependencyBackend ()

    for path in paths do
        out.WriteLine("== " + path)

        try
            inCompilation (fun () ->
                Frameworks.startModule path

                match Pipeline.runFrontend true path with
                | Some(env, typedAst, dllDeps, macros, patternMacros, hashMacros, clauseMacros, accMacros) when
                    not (Diagnostics.hasErrors ())
                    ->
                    let texts = List.map Name.text
                    let isLibrary = not (NameMap.containsKey (Name.ofString "main") env.Bindings)

                    let code =
                        Build.generateSource
                            env
                            typedAst
                            dllDeps
                            (texts macros)
                            (texts patternMacros)
                            (texts hashMacros)
                            (texts clauseMacros)
                            (texts accMacros)
                            path
                            isLibrary

                    out.WriteLine "CSHARP"
                    out.WriteLine(renumberCounters code)
                | _ -> out.WriteLine "NOT CHECKED")
        with ex ->
            out.WriteLine("ERROR " + ex.Message.Split('\n')[0])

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
        // `metadata DLL...`: the Bjolang metadata of each assembly.
        | "metadata" :: paths ->
            for p in paths do
                dumpMetadata out p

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
        // The environment the type checker starts each compilation from,
        // before the imports' facts join its registry, raw: what bjoc reads
        // until it builds it itself.
        | [ "prelude" ] ->
            inCompilation (fun () -> Dumper(out, "", { Raw = true }).Write 0 "" (box Prelude.prelude))
            0
        // Each binding of `Prelude.prelude`, a line `name: scheme` as `typed`
        // writes schemes, ` mutable` after a mutable one, sorted by name: what
        // bjoc's reading of `prelude` and its printing of types are checked
        // against.
        | [ "prelude-schemes" ] ->
            inCompilation (fun () ->
                let dumper = Dumper(out, "", { Raw = false })

                for n, b in NameMap.toList Prelude.prelude.Bindings |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(Name.text a, Name.text b)) do
                    let m = if b.IsMutable then " mutable" else ""
                    out.WriteLine $"%s{dumper.Name n}: %s{schemeText dumper b.Scheme}%s{m}")
            0
        // For each pair of the prelude's bindings, `a` up to `b` in name
        // order: both instantiated a level in, unified, and the first
        // generalized again at the level out. A line `a ~ b: RESULT ::
        // scheme | constraints`, RESULT `OK` or the error, its lines joined
        // by ` | `. What bjoc's unification is checked against.
        | [ "unify-pairs" ] ->
            inCompilation (fun () ->
                let env = Prelude.prelude
                let registry = env.Registry

                let bindings =
                    NameMap.toList env.Bindings
                    |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(Name.text a, Name.text b))
                    |> Array.ofList

                for i in 0 .. bindings.Length - 1 do
                    for j in i .. bindings.Length - 1 do
                        let n1, b1 = bindings[i]
                        let n2, b2 = bindings[j]
                        let dumper = Dumper(out, "", { Raw = false })
                        Unification.enterLevel ()
                        let t1, _, cs = Unification.instantiate registry b1.Scheme
                        let t2, _, _ = Unification.instantiate registry b2.Scheme

                        let result =
                            try
                                Unification.unify registry t1 t2
                                "OK"
                            with e ->
                                e.Message.Replace("\n", " | ")

                        Unification.exitLevel ()
                        let constraints =
                            cs
                            |> List.map (fun c -> $"(%s{dumper.Name c.TraitName} %s{dumper.Type c.TargetType})")
                            |> String.concat " "
                        let scheme = Unification.generalize env t1
                        out.WriteLine $"%s{Name.text n1} ~ %s{Name.text n2}: %s{result} :: %s{schemeText dumper scheme} | %s{constraints}")
            0
        | [ "builtins" ] ->
            for n in Prelude.builtinNames |> Seq.map Name.text |> Seq.sort do
                out.WriteLine n
            0
        | "imports" :: paths ->
            Console.SetOut Console.Error
            imports out paths
            0
        | [ "env-summary"; path ] ->
            Console.SetOut Console.Error
            envSummary out path
            0
        // `start-envs DIR FILE...`: each file's start environment, as
        // `start-env` writes it, to DIR/<the path with / as _>.env.
        | "bench-check" :: runs :: paths ->
            benchCheck (int runs) paths
            0
        | "start-envs" :: dir :: paths ->
            Console.SetOut Console.Error
            Directory.CreateDirectory dir |> ignore

            for path in paths do
                let target = Path.Combine(dir, path.Replace('/', '_') + ".env")

                try
                    use w = new StreamWriter(target)
                    startEnv w path
                with e ->
                    eprintfn $"start-envs: %s{path}: %s{e.Message}"

            0
        | [ "start-env"; path ] ->
            Console.SetOut Console.Error
            startEnv out path
            0
        | "typed" :: paths ->
            // What the frontend prints goes to stdout, through another
            // writer, and would land inside the dump.
            Console.SetOut Console.Error
            typed out paths
            Timing.report ()
            0
        | "inline" :: paths ->
            Console.SetOut Console.Error
            inlined out false "inline" paths
            0
        | "csharp" :: paths ->
            Console.SetOut Console.Error
            csharp out paths
            0
        | "fuse" :: paths ->
            Console.SetOut Console.Error
            inlined out false "fuse" paths
            0
        | "simplify" :: paths ->
            Console.SetOut Console.Error
            inlined out false "simplify" paths
            0
        | "lower" :: paths ->
            Console.SetOut Console.Error
            inlined out false "lower" paths
            0
        | "loop" :: paths ->
            Console.SetOut Console.Error
            inlined out false "loop" paths
            0
        | "doubles" :: paths ->
            Console.SetOut Console.Error
            inlined out false "doubles" paths
            0
        | "checks" :: paths ->
            Console.SetOut Console.Error
            inlined out false "checks" paths
            0
        | "rename" :: paths ->
            Console.SetOut Console.Error
            inlined out false "rename" paths
            0
        | "copies" :: paths ->
            Console.SetOut Console.Error
            inlined out false "copies" paths
            0
        | "passes" :: paths ->
            Console.SetOut Console.Error
            inlined out true "inline" paths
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
