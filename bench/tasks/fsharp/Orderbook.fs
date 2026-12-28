// Limit order book: add and cancel bid/ask limit orders, matching crossing
// orders FIFO at the best price.
module Orderbook

type Event =
    | Buy of int * int * int
    | Sell of int * int * int
    | Cancel of int

type Book =
    { Bids: Map<int, (int * int) list>
      Asks: Map<int, (int * int) list>
      Orders: Map<int, bool * int>
      TradedQty: int64
      TradedValue: int64 }

let parseEvent (line: string) =
    match line.Split ' ' with
    | [| "B"; id; price; qty |] -> Buy(int id, int price, int qty)
    | [| "S"; id; price; qty |] -> Sell(int id, int price, int qty)
    | [| "C"; id |] -> Cancel(int id)
    | _ -> failwith line

let addResting side price entry =
    let queue = Map.tryFind price side |> Option.defaultValue []
    Map.add price (queue @ [ entry ]) side

let removeResting side price id =
    match Map.tryFind price side with
    | None -> side
    | Some queue ->
        match List.filter (fun (rid, _) -> rid <> id) queue with
        | [] -> Map.remove price side
        | rest -> Map.add price rest side

let rec fillLevel queue qty levelPrice orders tq tv =
    if qty = 0 then
        0, queue, orders, tq, tv
    else
        match queue with
        | [] -> qty, [], orders, tq, tv
        | (rid, rqty) :: rest ->
            if rqty <= qty then
                fillLevel rest (qty - rqty) levelPrice (Map.remove rid orders) (tq + int64 rqty)
                    (tv + int64 rqty * int64 levelPrice)
            else
                0, (rid, rqty - qty) :: rest, orders, tq + int64 qty, tv + int64 qty * int64 levelPrice

let applyBuy book id price qty =
    let rec go q asks orders tq tv =
        if q > 0 && not (Map.isEmpty asks) then
            let askPrice, queue = Map.minKeyValue asks
            if askPrice <= price then
                let q2, queue2, orders2, tq2, tv2 = fillLevel queue q askPrice orders tq tv
                let asks2 = if List.isEmpty queue2 then Map.remove askPrice asks else Map.add askPrice queue2 asks
                go q2 asks2 orders2 tq2 tv2
            else
                q, asks, orders, tq, tv
        else
            q, asks, orders, tq, tv
    let q, asks, orders, tq, tv = go qty book.Asks book.Orders book.TradedQty book.TradedValue
    let bids2 = if q > 0 then addResting book.Bids price (id, q) else book.Bids
    let orders2 = if q > 0 then Map.add id (true, price) orders else orders
    { Bids = bids2; Asks = asks; Orders = orders2; TradedQty = tq; TradedValue = tv }

let applySell book id price qty =
    let rec go q bids orders tq tv =
        if q > 0 && not (Map.isEmpty bids) then
            let bidPrice, queue = Map.maxKeyValue bids
            if bidPrice >= price then
                let q2, queue2, orders2, tq2, tv2 = fillLevel queue q bidPrice orders tq tv
                let bids2 = if List.isEmpty queue2 then Map.remove bidPrice bids else Map.add bidPrice queue2 bids
                go q2 bids2 orders2 tq2 tv2
            else
                q, bids, orders, tq, tv
        else
            q, bids, orders, tq, tv
    let q, bids, orders, tq, tv = go qty book.Bids book.Orders book.TradedQty book.TradedValue
    let asks2 = if q > 0 then addResting book.Asks price (id, q) else book.Asks
    let orders2 = if q > 0 then Map.add id (false, price) orders else orders
    { Bids = bids; Asks = asks2; Orders = orders2; TradedQty = tq; TradedValue = tv }

let applyCancel book id =
    match Map.tryFind id book.Orders with
    | None -> book
    | Some(isBuy, price) ->
        let orders2 = Map.remove id book.Orders
        if isBuy then
            { book with Bids = removeResting book.Bids price id; Orders = orders2 }
        else
            { book with Asks = removeResting book.Asks price id; Orders = orders2 }

let step book ev =
    match ev with
    | Buy(id, price, qty) -> applyBuy book id price qty
    | Sell(id, price, qty) -> applySell book id price qty
    | Cancel id -> applyCancel book id

let normal (text: string) =
    let initial = { Bids = Map.empty; Asks = Map.empty; Orders = Map.empty; TradedQty = 0L; TradedValue = 0L }
    let final =
        text.TrimEnd().Split '\n'
        |> Array.fold (fun book line -> step book (parseEvent line)) initial
    let bestBid = if Map.isEmpty final.Bids then 0 else fst (Map.maxKeyValue final.Bids)
    let bestAsk = if Map.isEmpty final.Asks then 0 else fst (Map.minKeyValue final.Asks)
    $"{final.TradedQty} {final.TradedValue} {bestBid} {bestAsk} {final.Orders.Count}"
