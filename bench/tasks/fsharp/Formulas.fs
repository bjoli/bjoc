// Formulas of x, one a line. Each is parsed to a tree, differentiated,
// simplified, and evaluated at a few points.
module Formulas

open System

type Expr =
    | X
    | Num of int
    | Add of Expr * Expr
    | Mul of Expr * Expr

let rec sum cs =
    let left, rest = product cs
    sumRest left rest

and sumRest left cs =
    match cs with
    | '+' :: rest ->
        let right, rest = product rest
        sumRest (Add(left, right)) rest
    | _ -> left, cs

and product cs =
    let left, rest = atom cs
    productRest left rest

and productRest left cs =
    match cs with
    | '*' :: rest ->
        let right, rest = atom rest
        productRest (Mul(left, right)) rest
    | _ -> left, cs

and atom cs =
    match cs with
    | 'x' :: rest -> X, rest
    | '(' :: rest ->
        match sum rest with
        | e, ')' :: rest -> e, rest
        | _ -> failwith "no )"
    | _ -> number 0 cs

and number n cs =
    match cs with
    | c :: rest when Char.IsDigit c -> number (n * 10 + int c - 48) rest
    | _ -> Num n, cs

let rec derivative e =
    match e with
    | X -> Num 1
    | Num _ -> Num 0
    | Add(a, b) -> Add(derivative a, derivative b)
    | Mul(a, b) -> Add(Mul(derivative a, b), Mul(a, derivative b))

let rec simplify e =
    match e with
    | Add(a, b) ->
        match simplify a, simplify b with
        | Num 0, b -> b
        | a, Num 0 -> a
        | Num a, Num b -> Num(a + b)
        | a, b -> Add(a, b)
    | Mul(a, b) ->
        match simplify a, simplify b with
        | Num 0, _
        | _, Num 0 -> Num 0
        | Num 1, b -> b
        | a, Num 1 -> a
        | Num a, Num b -> Num(a * b)
        | a, b -> Mul(a, b)
    | _ -> e

let rec value x e =
    match e with
    | X -> x
    | Num n -> n
    | Add(a, b) -> value x a + value x b
    | Mul(a, b) -> value x a * value x b

let rec size e =
    match e with
    | Add(a, b)
    | Mul(a, b) -> 1 + size a + size b
    | _ -> 1

let normal (text: string) =
    let derivatives =
        text.TrimEnd().Split '\n'
        |> Seq.map (List.ofSeq >> sum >> fst >> derivative >> simplify)
        |> List.ofSeq
    let values = List.fold (+) 0 [ for e in derivatives do for x in 0 .. 9 -> value x e ]
    $"{List.sumBy size derivatives} {values}"
