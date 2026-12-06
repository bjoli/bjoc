/// The F# compiler's lexer, run as ../src/main.bjo runs the port.
///
/// - `dump FILE...`: the tokens of each file, one to a line, in the text
///   ../src/main.bjo writes.
/// - `bench RUNS FILE...`: lexes every file once to warm up, then RUNS times,
///   and writes the time of each run and their median.
/// - `read FILE...`, `bench-read RUNS FILE...`: the same for `Pipeline.read`.
module Program

open System
open System.Diagnostics
open System.IO
open System.Collections.Generic
open System.Text
open System.Text.RegularExpressions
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
