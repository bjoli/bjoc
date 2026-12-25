// AoC 2025 day 6: problems side by side, with blank columns between them and
// the operator in the last row. The numbers are the rows of a problem, and then
// its columns, read from the top.
module Columns

open System

let normal (text: string) =
    let lines = text.TrimEnd('\n').Split '\n'
    let width = lines |> Array.map String.length |> Array.max
    let rows = lines |> Array.map (fun l -> l.PadRight width)
    let last = rows.Length - 1
    let number chars = chars |> Seq.filter Char.IsDigit |> Seq.fold (fun n c -> n * 10L + int64 c - int64 '0') 0L
    let blank c = rows |> Array.forall (fun r -> r[c] = ' ')
    // The first column of each problem, and the one after its last.
    let problems =
        let edges = [ -1; yield! Seq.filter blank (seq { 0 .. width - 1 }); width ]
        List.pairwise edges |> List.map (fun (a, b) -> a + 1, b) |> List.filter (fun (a, b) -> a < b)
    let solve numbers =
        problems
        |> List.sumBy (fun (from, till) ->
            let op = if rows[last].Substring(from, till - from).Contains '*' then (*) else (+)
            numbers from till |> Seq.reduce op)
    let byRow = solve (fun from till -> seq { for r in 0 .. last - 1 -> number rows[r].[from .. till - 1] })
    let byColumn = solve (fun from till -> seq { for c in from .. till - 1 -> number (seq { for r in 0 .. last - 1 -> rows[r][c] }) })
    $"{byRow} {byColumn}"

// The rows are of one length, and a problem starts where its operator stands.
let fast (text: string) =
    let stride = text.IndexOf '\n' + 1
    let last = text.TrimEnd('\n').LastIndexOf '\n' + 1
    let width = stride - 1
    let mutable byRow = 0L
    let mutable byColumn = 0L
    let mutable from = 0
    while from < width do
        let op = text[last + from]
        let mutable till = from + 1
        while till < width && text[last + till] = ' ' do till <- till + 1
        let stop = if till < width then till - 1 else width
        let unit = if op = '*' then 1L else 0L
        let mutable rows = unit
        let mutable row = 0
        while row < last do
            let mutable n = 0L
            for c in from .. stop - 1 do
                let d = int text[row + c] - 48
                if d >= 0 then n <- n * 10L + int64 d
            rows <- if op = '*' then rows * n else rows + n
            row <- row + stride
        let mutable columns = unit
        for c in from .. stop - 1 do
            let mutable n = 0L
            let mutable at = c
            while at < last do
                let d = int text[at] - 48
                if d >= 0 then n <- n * 10L + int64 d
                at <- at + stride
            columns <- if op = '*' then columns * n else columns + n
        byRow <- byRow + rows
        byColumn <- byColumn + columns
        from <- till
    $"{byRow} {byColumn}"
