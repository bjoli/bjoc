// AoC 2025 day 4: a roll (@) is reachable with fewer than four rolls among its
// eight neighbours. How many are, and how many go when reachable rolls are
// removed until none are left to reach.
module Grid

let normal (text: string) =
    let lines = text.TrimEnd().Split '\n'
    let h, w = lines.Length, lines[0].Length
    let cells = Array2D.init h w (fun y x -> lines[y][x] = '@')
    let isRoll x y = x >= 0 && x < w && y >= 0 && y < h && cells[y, x]

    let neighbours x y =
        let mutable n = 0
        for dy in -1 .. 1 do
            for dx in -1 .. 1 do
                if (dx <> 0 || dy <> 0) && isRoll (x + dx) (y + dy) then n <- n + 1
        n

    let reachable () =
        [ for y in 0 .. h - 1 do
              for x in 0 .. w - 1 do
                  if isRoll x y && neighbours x y < 4 then x, y ]

    let rec removeAll removed =
        match reachable () with
        | [] -> removed
        | rolls ->
            for x, y in rolls do cells[y, x] <- false
            removeAll (removed + rolls.Length)

    $"{(reachable ()).Length} {removeAll 0}"

// One flat array with a margin of empty cells, so that no neighbour is outside.
let fast (text: string) =
    let w = text.IndexOf '\n'
    let h = text.TrimEnd().Length / w
    let stride = w + 2
    let cells = Array.zeroCreate<byte> (stride * (h + 2))
    let mutable at = stride + 1
    let mutable x = 0
    for c in text do
        if c = '\n' then
            at <- at + stride - x
            x <- 0
        else
            if c = '@' then cells[at] <- 1uy
            at <- at + 1
            x <- x + 1
    let found = Array.zeroCreate<int> (w * h)

    let reachable () =
        let mutable n = 0
        for y in 1 .. h do
            for i in y * stride + 1 .. y * stride + w do
                if cells[i] <> 0uy then
                    let around =
                        int cells[i - stride - 1] + int cells[i - stride] + int cells[i - stride + 1]
                        + int cells[i - 1] + int cells[i + 1]
                        + int cells[i + stride - 1] + int cells[i + stride] + int cells[i + stride + 1]
                    if around < 4 then
                        found[n] <- i
                        n <- n + 1
        n

    let first = reachable ()
    let mutable n = first
    let mutable removed = 0
    while n > 0 do
        for k in 0 .. n - 1 do cells[found[k]] <- 0uy
        removed <- removed + n
        n <- reachable ()
    $"{first} {removed}"
