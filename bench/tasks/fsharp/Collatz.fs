// The number below N whose Collatz chain is the longest, with the chains as
// lazy sequences.
module Collatz

let chain n =
    n
    |> Seq.unfold (fun n ->
        if n = 0L then None
        elif n = 1L then Some(n, 0L)
        elif n % 2L = 0L then Some(n, n / 2L)
        else Some(n, 3L * n + 1L))

let normal (text: string) =
    let below = int (text.TrimEnd())
    let longest = seq { 1 .. below - 1 } |> Seq.maxBy (fun n -> Seq.length (chain (int64 n)))
    let evens = chain (int64 longest) |> Seq.filter (fun n -> n % 2L = 0L) |> Seq.length
    $"{longest} {evens}"
