// AoC 2025 day 8: connect boxes, closest pairs first. The product of the three
// largest circuits after 1000 pairs, and of the X coordinates of the pair that
// makes one circuit.
module Circuits

let normal (text: string) =
    let boxes = text.TrimEnd().Split '\n' |> Array.map (fun l -> l.Split ',' |> Array.map int64)
    let n = boxes.Length
    let dist2 (a: int64[]) (b: int64[]) = Array.fold2 (fun sum x y -> sum + (x - y) * (x - y)) 0L a b
    // Distance, i and j in one int64: 10 bits an index.
    let pairs =
        [| for i in 0 .. n - 1 do
               for j in i + 1 .. n - 1 do
                   (dist2 boxes[i] boxes[j] <<< 20) ||| int64 (i * 1024 + j) |]
        |> Array.sort
    let ends p = int (pairs[p] >>> 10) &&& 1023, int pairs[p] &&& 1023
    let parent = Array.init n id
    let size = Array.create n 1

    let rec root i =
        if parent[i] = i then i
        else
            let r = root parent[i]
            parent[i] <- r
            r

    // Whether joining the pair merged two circuits.
    let join p =
        let i, j = ends p
        let a, b = root i, root j
        if a = b then false
        else
            parent[a] <- b
            size[b] <- size[b] + size[a]
            true

    for p in 0 .. 999 do join p |> ignore
    let sizes = [| for i in 0 .. n - 1 do if root i = i then size[i] |] |> Array.sortDescending

    let rec last p left =
        if not (join p) then last (p + 1) left
        elif left = 2 then p
        else last (p + 1) (left - 1)

    let i, j = ends (last 1000 sizes.Length)
    $"{sizes[0] * sizes[1] * sizes[2]} {boxes[i][0] * boxes[j][0]}"

let fast (text: string) =
    let coords = ResizeArray<int64>()
    let mutable n = 0L
    for c in text do
        if c >= '0' then n <- n * 10L + int64 (int c - 48)
        else
            coords.Add n
            n <- 0L
    let coords = coords.ToArray()
    let n = coords.Length / 3
    let pairs = Array.zeroCreate<int64> (n * (n - 1) / 2)
    let mutable k = 0
    for i in 0 .. n - 1 do
        let x, y, z = coords[3 * i], coords[3 * i + 1], coords[3 * i + 2]
        for j in i + 1 .. n - 1 do
            let dx, dy, dz = coords[3 * j] - x, coords[3 * j + 1] - y, coords[3 * j + 2] - z
            pairs[k] <- ((dx * dx + dy * dy + dz * dz) <<< 20) ||| int64 (i * 1024 + j)
            k <- k + 1
    System.Array.Sort pairs
    let parent = Array.init n id
    let size = Array.create n 1

    let root i =
        let mutable i = i
        while parent[i] <> i do
            parent[i] <- parent[parent[i]]
            i <- parent[i]
        i

    let join (pair: int64) =
        let a, b = root (int (pair >>> 10) &&& 1023), root (int pair &&& 1023)
        if a = b then false
        else
            parent[a] <- b
            size[b] <- size[b] + size[a]
            true

    let mutable left = n
    for p in 0 .. 999 do
        if join pairs[p] then left <- left - 1
    let mutable a, b, c = 0, 0, 0
    for i in 0 .. n - 1 do
        if parent[i] = i then
            let s = size[i]
            if s > a then
                c <- b
                b <- a
                a <- s
            elif s > b then
                c <- b
                b <- s
            elif s > c then c <- s
    let mutable p = 999
    while left > 1 do
        p <- p + 1
        if join pairs[p] then left <- left - 1
    let i, j = int (pairs[p] >>> 10) &&& 1023, int pairs[p] &&& 1023
    $"{a * b * c} {coords[3 * i] * coords[3 * j]}"
