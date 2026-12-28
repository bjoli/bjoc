// Multilingual Unicode text pipeline: lowercase, count scalars, alphabetic
// scalars, and extended grapheme clusters, and find the ten most frequent words.
module Unicode

open System
open System.Globalization
open System.Text

let normal (text: string) =
    let lower = text.TrimEnd().ToLowerInvariant()
    let mutable scalars = 0
    let mutable letters = 0
    for r in lower.EnumerateRunes() do
        scalars <- scalars + 1
        if Rune.IsLetter r then letters <- letters + 1
    let mutable graphemes = 0
    let e = StringInfo.GetTextElementEnumerator lower
    while e.MoveNext() do graphemes <- graphemes + 1
    let top =
        lower.Split ' '
        |> Array.countBy id
        |> Array.sortWith (fun (w1, n1) (w2, n2) ->
            let c = compare n2 n1
            if c <> 0 then c else String.CompareOrdinal(w1, w2))
        |> Array.take 10
        |> Array.map (fun (w, n) -> $"{w}={n}")
        |> String.concat " "
    $"{scalars} {letters} {graphemes} {top}"
