// AoC 2021 day 15: the least total risk of a way from the top left corner to
// the bottom right one, by Dijkstra's algorithm.
module Route

open System.Collections.Generic

let normal (text: string) =
    let risks = text.TrimEnd().Split '\n' |> Array.map (Seq.map (fun c -> int c - 48) >> Array.ofSeq)
    let h, w = risks.Length, risks[0].Length
    let queue = PriorityQueue()
    let seen = HashSet()
    queue.Enqueue((0, 0), 0)
    let rec go () =
        match queue.TryDequeue() with
        | false, _, _ -> failwith "no way"
        | _, at, risk when at = (w - 1, h - 1) -> string risk
        | _, at, risk ->
            if seen.Add at then
                let x, y = at
                for dx, dy in [ 1, 0; 0, 1; -1, 0; 0, -1 ] do
                    let nx, ny = x + dx, y + dy
                    if nx >= 0 && nx < w && ny >= 0 && ny < h && not (seen.Contains((nx, ny))) then
                        queue.Enqueue((nx, ny), risk + risks[ny][nx])
            go ()
    go ()
