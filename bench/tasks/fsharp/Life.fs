// The Game of Life on an endless board, as a set of the living cells. How many
// live after fifty generations.
module Life

open System.Collections.Generic

let neighbours (x, y) =
    [ for dx in -1 .. 1 do
          for dy in -1 .. 1 do
              if (dx, dy) <> (0, 0) then x + dx, y + dy ]

let generation (alive: HashSet<int * int>) =
    alive
    |> Seq.collect neighbours
    |> Seq.countBy id
    |> Seq.filter (fun (cell, n) -> n = 3 || n = 2 && alive.Contains cell)
    |> Seq.map fst
    |> HashSet

let normal (text: string) =
    let start =
        HashSet
            [ for y, line in text.TrimEnd().Split '\n' |> Seq.indexed do
                  for x, c in Seq.indexed line do
                      if c = '#' then x, y ]
    string (Seq.fold (fun alive _ -> generation alive) start (seq { 1 .. 50 })).Count
