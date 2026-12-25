// A calculator whose buttons change the display, which keeps its value when a
// press would reach 10000. The sum of the distinct values that one to three
// presses give, and of every value that can be reached.
module Calculator

open System
open System.Collections.Generic

let evaluate sum op =
    let replace (a: string) (b: string) = int ((string sum).Replace(a, b))
    let next =
        match op with
        | "[/3]" -> sum / 3
        | "[*9]" -> sum * 9
        | "[9]" -> sum * 10 + 9
        | "[*7]" -> sum * 7
        | "[bksp]" -> sum / 10
        | "[oct]" -> int (Convert.ToString(sum, 8))
        | "[0->3]" -> replace "0" "3"
        | "[1->9]" -> replace "1" "9"
        | "[7]" -> sum * 10 + 7
        | _ -> failwith op
    if next >= 10000 then sum else next

let normal (text: string) =
    let buttons = text.Trim().Split ' '
    let presses =
        [ for a in buttons do
              [ a ]
              for b in buttons do
                  [ a; b ]
                  for c in buttons do [ a; b; c ] ]
    let distinct = presses |> List.map (List.fold evaluate 0) |> List.distinct |> List.sum
    let visited = HashSet [ 0 ]

    let rec search frontier acc =
        let next = [ for v in frontier do
                         for op in buttons do
                             let n = evaluate v op
                             if visited.Add n then n ]
        if next.IsEmpty then acc else search next (acc + List.sum next)

    $"{distinct} {search [ 0 ] 0}"

let private codes = [| "[/3]"; "[*9]"; "[9]"; "[*7]"; "[bksp]"; "[oct]"; "[0->3]"; "[1->9]"; "[7]" |]

// Buttons are numbers, and digits are changed by arithmetic.
let private press sum op =
    let digits from into radix =
        let mutable n = sum
        let mutable unit = 1
        let mutable out = 0
        while n > 0 || unit = 1 do
            let d = n % radix
            out <- out + unit * (if d = from then into else d)
            unit <- unit * 10
            n <- n / radix
        out
    let next =
        match op with
        | 0 -> sum / 3
        | 1 -> sum * 9
        | 2 -> sum * 10 + 9
        | 3 -> sum * 7
        | 4 -> sum / 10
        | 5 -> digits -1 0 8
        | 6 -> digits 0 3 10
        | 7 -> digits 1 9 10
        | _ -> sum * 10 + 7
    if next >= 10000 then sum else next

let fast (text: string) =
    let buttons = text.Trim().Split ' ' |> Array.map (fun b -> Array.IndexOf(codes, b))
    let seen = Array.zeroCreate<bool> 10000
    let mutable distinct = 0
    let count v =
        if not seen[v] then
            seen[v] <- true
            v
        else 0
    for a in buttons do
        let va = press 0 a
        distinct <- distinct + count va
        for b in buttons do
            let vb = press va b
            distinct <- distinct + count vb
            for c in buttons do
                distinct <- distinct + count (press vb c)
    Array.Clear seen
    let queue = Array.zeroCreate<int> 10000
    seen[0] <- true
    let mutable head = 0
    let mutable tail = 1
    let mutable sum = 0
    while head < tail do
        let v = queue[head]
        head <- head + 1
        for op in buttons do
            let n = press v op
            if not seen[n] then
                seen[n] <- true
                queue[tail] <- n
                tail <- tail + 1
                sum <- sum + n
    $"{distinct} {sum}"
