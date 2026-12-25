// AoC 2025 day 3: the largest number that 2, and 12, digits of each line make,
// in the order they stand. The sums over the lines.
module Digits

let normal (text: string) =
    let banks = text.TrimEnd().Split '\n' |> Array.map (Seq.map (fun c -> int c - int '0') >> Array.ofSeq)

    let joltage k (ds: int[]) =
        let rec pick j from acc =
            if j = k then acc
            else
                // Leaves room for the digits still to pick.
                let i = seq { from .. ds.Length - (k - j) } |> Seq.maxBy (fun i -> ds[i])
                pick (j + 1) (i + 1) (acc * 10L + int64 ds[i])
        pick 0 0 0L

    let total k = banks |> Array.sumBy (joltage k)
    $"{total 2} {total 12}"

let fast (text: string) =
    let joltage (start: int) (stop: int) k =
        let mutable from = start
        let mutable acc = 0L
        for left in k - 1 .. -1 .. 0 do
            let mutable best = from
            for i in from + 1 .. stop - left - 1 do
                if text[i] > text[best] then best <- i
            acc <- acc * 10L + int64 (int text[best] - 48)
            from <- best + 1
        acc
    let mutable two = 0L
    let mutable twelve = 0L
    let mutable start = 0
    while start < text.Length do
        let stop = text.IndexOf('\n', start)
        two <- two + joltage start stop 2
        twelve <- twelve + joltage start stop 12
        start <- stop + 1
    $"{two} {twelve}"
