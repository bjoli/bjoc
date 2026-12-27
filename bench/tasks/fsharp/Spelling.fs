// For each misspelled word, the word in the list that is the fewest edits away.
module Spelling

let distance (a: string) (b: string) =
    let nextRow (row: int[]) c =
        ((row[0] + 1, 0), b)
        ||> Seq.scan (fun (left, i) d ->
            min (min left row[i + 1] + 1) (row[i] + (if c = d then 0 else 1)), i + 1)
        |> Seq.map fst
        |> Array.ofSeq
    Seq.fold nextRow [| 0 .. b.Length |] a |> Array.last

let normal (text: string) =
    let lines = text.TrimEnd().Split '\n'
    let known = lines[0].Split ' '
    lines[1].Split ' '
    |> Array.map (fun w -> known |> Array.minBy (distance w))
    |> String.concat " "
