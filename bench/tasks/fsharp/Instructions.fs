// AoC 2024 day 3: the sum of the products of each mul(X,Y), and of those that a
// don't() before them has not switched off.
module Instructions

open System.Text.RegularExpressions

let private instruction = Regex(@"mul\(([0-9]{1,3}),([0-9]{1,3})\)|do\(\)|don't\(\)", RegexOptions.Compiled)

let normal (text: string) =
    let all, enabled, _ =
        instruction.Matches text
        |> Seq.fold
            (fun (all, enabled, on) m ->
                match m.Value with
                | "do()" -> all, enabled, true
                | "don't()" -> all, enabled, false
                | _ ->
                    let product = int64 m.Groups[1].Value * int64 m.Groups[2].Value
                    all + product, (if on then enabled + product else enabled), on)
            (0L, 0L, true)
    $"{all} {enabled}"

let fast (text: string) =
    let is (s: string) at = System.String.CompareOrdinal(text, at, s, 0, s.Length) = 0
    let mutable all = 0L
    let mutable enabled = 0L
    let mutable on = true
    let mutable at = 0
    // The number at `at`, of one to three digits and then `stop`, or -1.
    let number stop =
        let from = at
        let mutable n = 0L
        while at < text.Length && at < from + 3 && System.Char.IsAsciiDigit text[at] do
            n <- n * 10L + int64 (int text[at] - 48)
            at <- at + 1
        if at > from && at < text.Length && text[at] = stop then
            at <- at + 1
            n
        else -1L
    while at < text.Length do
        match text[at] with
        | 'm' when is "mul(" at ->
            at <- at + 4
            let x = number ','
            if x >= 0L then
                let y = number ')'
                if y >= 0L then
                    all <- all + x * y
                    if on then enabled <- enabled + x * y
        | 'd' when is "do()" at ->
            on <- true
            at <- at + 4
        | 'd' when is "don't()" at ->
            on <- false
            at <- at + 7
        | _ -> at <- at + 1
    $"{all} {enabled}"
