// In how many ways N queens fit on an N by N board, none attacking another.
module Queens

let safe column queens =
    queens |> List.indexed |> List.forall (fun (i, q) -> q <> column && abs (q - column) <> i + 1)

let rec place n row queens =
    if row = n then 1
    else List.sum [ for c in 0 .. n - 1 do if safe c queens then place n (row + 1) (c :: queens) ]

let normal (text: string) = string (place (int (text.TrimEnd())) 0 [])
