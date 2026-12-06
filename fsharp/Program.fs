/// The F# compiler's lexer, run as ../src/main.bjo runs the port.
///
/// - `dump FILE...`: the tokens of each file, one to a line, in the text
///   ../src/main.bjo writes.
/// - `bench RUNS FILE...`: lexes every file once to warm up, then RUNS times,
///   and writes the time of each run and their median.
module Program

open System
open System.Diagnostics
open System.IO
open System.Text
open Bjolang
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

let private bench (runs: int) (paths: string list) =
    let sources = paths |> List.map (fun p -> p, File.ReadAllText p)
    let bytes = paths |> List.sumBy (fun p -> int (FileInfo(p).Length))

    let lexAll () =
        let mutable total = 0

        for path, text in sources do
            try
                total <- total + List.length (tokenize path text)
            with _ ->
                ()

        total

    let sw = Stopwatch.StartNew()
    let tokens = lexAll ()
    sw.Stop()
    printfn $"files %d{List.length paths}, bytes %d{bytes}, tokens %d{tokens}"
    printfn $"first run %d{int sw.Elapsed.TotalMicroseconds} us"

    let times =
        [ for k in 0 .. runs - 1 do
              let before = GC.GetAllocatedBytesForCurrentThread()
              let sw = Stopwatch.StartNew()
              lexAll () |> ignore
              sw.Stop()
              let after = GC.GetAllocatedBytesForCurrentThread()

              if k = 0 then
                  printfn $"allocated per run %d{(after - before) / 1024L} KB"

              int64 sw.Elapsed.TotalMicroseconds ]

    printfn "runs (us) %s" (times |> List.map string |> String.concat " ")
    printfn $"median %d{(List.sort times)[List.length times / 2]} us"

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
        | _ ->
            out.WriteLine "usage: LexBench dump FILE... | LexBench bench RUNS FILE..."
            1

    out.Flush()
    code
