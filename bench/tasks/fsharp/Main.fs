// Times one version of one task: TASK VERSION INPUT. Prints the answer, the
// milliseconds of the first call, the best and the middle of the calls made in
// the second after a second of warming up, and the bytes a call allocates.
module Main

open System
open System.Diagnostics
open System.IO

let solvers =
    dict [ "grid normal", Grid.normal; "grid fast", Grid.fast
           "ranges normal", Ranges.normal; "ranges fast", Ranges.fast
           "circuits normal", Circuits.normal; "circuits fast", Circuits.fast
           "calculator normal", Calculator.normal; "calculator fast", Calculator.fast
           "digits normal", Digits.normal; "digits fast", Digits.fast
           "columns normal", Columns.normal; "columns fast", Columns.fast
           "paths normal", Paths.normal; "paths fast", Paths.fast
           "instructions normal", Instructions.normal; "instructions fast", Instructions.fast
           "updates normal", Updates.normal; "updates fast", Updates.fast
           "words normal", Words.normal
           "orders normal", Orders.normal
           "formulas normal", Formulas.normal
           "life normal", Life.normal
           "route normal", Route.normal
           "machine normal", Machine.normal
           "clusters normal", Clusters.normal
           "queens normal", Queens.normal
           "collatz normal", Collatz.normal
           "spelling normal", Spelling.normal
           "orderbook normal", Orderbook.normal
           "interp normal", Interp.normal
           "unicode normal", Unicode.normal ]

[<EntryPoint>]
let main args =
    let solve = solvers[$"{args[0]} {args[1]}"]
    let text = File.ReadAllText args[2]
    let time () =
        let start = Stopwatch.GetTimestamp()
        let answer = solve text
        answer, Stopwatch.GetElapsedTime(start).TotalMilliseconds
    let answer, first = time ()
    let warm = Stopwatch.StartNew()
    while warm.ElapsedMilliseconds < 1000L do time () |> ignore
    let times = ResizeArray<float>()
    let before = GC.GetAllocatedBytesForCurrentThread()
    warm.Restart()
    while warm.ElapsedMilliseconds < 1000L do times.Add(snd (time ()))
    let bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / int64 times.Count
    times.Sort()
    printfn "%s|%.4f|%.4f|%.4f|%d" answer first times[0] times[times.Count / 2] bytes
    0
