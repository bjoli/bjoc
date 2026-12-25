// AoC 2025 day 5: how many of the IDs some range covers, and how many IDs the
// ranges cover in all.
module Ranges

let normal (text: string) =
    let parts = text.TrimEnd().Split "\n\n"
    let ranges =
        parts[0].Split '\n'
        |> Array.map (fun l ->
            let p = l.Split '-'
            int64 p[0], int64 p[1])
    let ids = parts[1].Split '\n' |> Array.map int64
    let covered =
        ids
        |> Array.filter (fun id -> ranges |> Array.exists (fun (lo, hi) -> lo <= id && id <= hi))
        |> Array.length
    // next is the first ID not yet counted.
    let total, _ =
        ranges
        |> Array.sort
        |> Array.fold (fun (sum, next) (lo, hi) -> sum + max 0L (hi + 1L - max lo next), max next (hi + 1L)) (0L, 0L)
    $"{covered} {total}"

let fast (text: string) =
    let mutable at = 0
    let number () =
        let mutable n = 0L
        while at < text.Length && text[at] >= '0' do
            n <- n * 10L + int64 (int text[at] - 48)
            at <- at + 1
        at <- at + 1
        n
    let los = ResizeArray<int64>()
    let his = ResizeArray<int64>()
    while text[at] <> '\n' do
        los.Add(number ())
        his.Add(number ())
    at <- at + 1
    let los, his = los.ToArray(), his.ToArray()
    System.Array.Sort(los, his)
    let mutable covered = 0
    while at < text.Length do
        let id = number ()
        let mutable i = 0
        while i < los.Length && not (los[i] <= id && id <= his[i]) do i <- i + 1
        if i < los.Length then covered <- covered + 1
    let mutable total = 0L
    let mutable next = 0L
    for i in 0 .. los.Length - 1 do
        total <- total + max 0L (his[i] + 1L - max los[i] next)
        next <- max next (his[i] + 1L)
    $"{covered} {total}"
