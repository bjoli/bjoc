// Orders, one a line. What each region sold for, the most first, and the
// customer who bought for the most in each.
module Orders

type Order =
    { Customer: string
      Region: string
      Quantity: int
      Cents: int }

let parseOrder (line: string) =
    match line.Split ',' with
    | [| customer; region; _; quantity; cents |] ->
        { Customer = customer; Region = region; Quantity = int quantity; Cents = int cents }
    | _ -> failwith line

let amount o = int64 (o.Quantity * o.Cents)

let bestCustomer orders =
    orders
    |> Array.groupBy _.Customer
    |> Array.map (fun (customer, os) -> customer, Array.sumBy amount os)
    |> Array.sortBy fst
    |> Array.maxBy snd
    |> fst

let normal (text: string) =
    text.TrimEnd().Split '\n'
    |> Array.map parseOrder
    |> Array.filter (fun o -> o.Quantity > 1)
    |> Array.groupBy _.Region
    |> Array.map (fun (region, os) -> region, Array.sumBy amount os, bestCustomer os)
    |> Array.sortByDescending (fun (_, sum, _) -> sum)
    |> Array.map (fun (region, sum, customer) -> $"{region}:{sum}:{customer}")
    |> String.concat " "
