// AoC 2024 day 5: rules X|Y say that page X comes before page Y. The sum of the
// middle pages of the updates in order, and of the others once they are sorted.
module Updates

open System.Collections.Generic

let normal (text: string) =
    let parts = text.TrimEnd().Split "\n\n"
    let rules =
        parts[0].Split '\n'
        |> Seq.map (fun l ->
            let p = l.Split '|'
            int p[0], int p[1])
        |> HashSet
    let updates = parts[1].Split '\n' |> Array.map (fun l -> l.Split ',' |> Array.map int)
    let before a b = rules.Contains((a, b))
    let order a b = if before a b then -1 elif before b a then 1 else 0
    let inOrder u = u |> Array.pairwise |> Array.forall (fun (a, b) -> not (before b a))
    let middle (u: int[]) = u[u.Length / 2]
    let right, wrong = updates |> Array.partition inOrder
    $"{right |> Array.sumBy middle} {wrong |> Array.sumBy (Array.sortWith order >> middle)}"

let fast (text: string) =
    let before = Array.zeroCreate<bool> (128 * 128)
    let digits at = (int text[at] - 48) * 10 + int text[at + 1] - 48
    let mutable at = 0
    while text[at] <> '\n' do
        before[digits at * 128 + digits (at + 3)] <- true
        at <- at + 6
    at <- at + 1
    let pages = Array.zeroCreate<int> 100
    let mutable right = 0
    let mutable wrong = 0
    while at < text.Length do
        let mutable n = 0
        let mutable more = true
        while more do
            pages[n] <- digits at
            n <- n + 1
            more <- text[at + 2] = ','
            at <- at + 3
        let mutable moved = false
        for i in 1 .. n - 1 do
            let page = pages[i]
            let mutable j = i - 1
            while j >= 0 && before[page * 128 + pages[j]] do
                pages[j + 1] <- pages[j]
                moved <- true
                j <- j - 1
            pages[j + 1] <- page
        if moved then wrong <- wrong + pages[n / 2] else right <- right + pages[n / 2]
    $"{right} {wrong}"
