// K-means: points are moved to the nearest of eight centres, and each centre to
// the middle of its points, ten times.
module Clusters

type Point = { X: float; Y: float }

let parsePoint (line: string) =
    match line.Split ',' with
    | [| x; y |] -> { X = float x; Y = float y }
    | _ -> failwith line

let distance a b =
    let dx, dy = a.X - b.X, a.Y - b.Y
    dx * dx + dy * dy

let nearest centres p = Array.minBy (distance p) centres

let middle points =
    { X = Array.averageBy _.X points; Y = Array.averageBy _.Y points }

let move centres points =
    points |> Array.groupBy (nearest centres) |> Array.map (fun (_, ps) -> middle ps)

let normal (text: string) =
    let points = text.TrimEnd().Split '\n' |> Array.map parsePoint
    let centres = Seq.fold (fun centres _ -> move centres points) (Array.take 8 points) (seq { 1 .. 10 })
    centres |> Array.map (fun c -> int (1000.0 * c.X)) |> Array.sort |> Array.map string |> String.concat " "
