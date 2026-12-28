// A small lexically-scoped functional interpreter: S-expression parser,
// algebraic AST/Value types, closures, and persistent Map environments.
module Interp

open System

type Expr =
    | ENum of int
    | ESym of string
    | ENil
    | EIf of Expr * Expr * Expr
    | EDef of string * Expr
    | EBegin of Expr list
    | EFn of string list * Expr
    | ECall of Expr * Expr list

type Value =
    | VInt of int
    | VBool of bool
    | VNil
    | VPair of Value * Value
    | VPrim of string
    | VClosure of string list * Expr * Map<string, Value>
    | VRecClosure of string * string list * Expr * Map<string, Value>

let tokenize (text: string) =
    text
        .Replace("(", " ( ")
        .Replace(")", " ) ")
        .Replace("\n", " ")
        .Replace("\r", " ")
        .Replace("\t", " ")
        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
    |> Array.toList

let rec expectSyms exprs =
    match exprs with
    | [] -> []
    | ESym s :: rest -> s :: expectSyms rest
    | _ -> failwith "expected parameter symbol"

let rec parseList tokens =
    match tokens with
    | ")" :: rest -> [], rest
    | [] -> failwith "unclosed ("
    | _ ->
        let head, rest = parseExpr tokens
        let tail, rest2 = parseList rest
        head :: tail, rest2

and parseExpr tokens =
    match tokens with
    | "(" :: rest ->
        let items, rest2 = parseList rest
        let form =
            match items with
            | [ ESym "if"; c; t; e ] -> EIf(c, t, e)
            | [ ESym "def"; ESym name; rhs ] -> EDef(name, rhs)
            | ESym "begin" :: body -> EBegin body
            | [ ESym "fn"; ECall(ESym firstP, moreP); body ] -> EFn(firstP :: expectSyms moreP, body)
            | fnExpr :: args -> ECall(fnExpr, args)
            | _ -> failwith "invalid form"
        form, rest2
    | "nil" :: rest -> ENil, rest
    | tok :: rest ->
        match Int32.TryParse tok with
        | true, n -> ENum n, rest
        | false, _ -> ESym tok, rest
    | [] -> failwith "unexpected eof"

let asInt v =
    match v with
    | VInt n -> n
    | _ -> failwith "expected int"

let truthy v =
    match v with
    | VBool b -> b
    | VNil -> false
    | _ -> true

let rec bindParams env paramsList args =
    match paramsList, args with
    | [], [] -> env
    | p :: ps, a :: rest -> bindParams (Map.add p a env) ps rest
    | _ -> failwith "arity mismatch"

let rec evalArgs env exprs =
    match exprs with
    | [] -> []
    | e :: rest -> eval env e :: evalArgs env rest

and evalBegin env exprs =
    match exprs with
    | EDef(name, EFn(ps, body)) :: rest -> evalBegin (Map.add name (VRecClosure(name, ps, body, env)) env) rest
    | EDef(name, rhs) :: rest -> evalBegin (Map.add name (eval env rhs) env) rest
    | [ last ] -> eval env last
    | e :: rest ->
        eval env e |> ignore
        evalBegin env rest
    | [] -> VNil

and applyVal fn args =
    match fn with
    | VClosure(ps, body, env) -> eval (bindParams env ps args) body
    | VRecClosure(name, ps, body, env) -> eval (bindParams (Map.add name fn env) ps args) body
    | VPrim op ->
        match op, args with
        | "+", [ a; b ] -> VInt(asInt a + asInt b)
        | "-", [ a; b ] -> VInt(asInt a - asInt b)
        | "*", [ a; b ] -> VInt(asInt a * asInt b)
        | "/", [ a; b ] -> VInt(asInt a / asInt b)
        | "=", [ a; b ] -> VBool(asInt a = asInt b)
        | "<", [ a; b ] -> VBool(asInt a < asInt b)
        | "<=", [ a; b ] -> VBool(asInt a <= asInt b)
        | ">=", [ a; b ] -> VBool(asInt a >= asInt b)
        | "cons", [ a; b ] -> VPair(a, b)
        | "car", [ VPair(a, _) ] -> a
        | "cdr", [ VPair(_, b) ] -> b
        | "null?", [ VNil ] -> VBool true
        | "null?", [ _ ] -> VBool false
        | "pair?", [ VPair _ ] -> VBool true
        | "pair?", [ _ ] -> VBool false
        | _ -> failwith $"bad prim {op}"
    | _ -> failwith "not callable"

and eval env expr =
    match expr with
    | ENum n -> VInt n
    | ENil -> VNil
    | ESym name -> Map.find name env
    | EIf(c, t, e) -> if truthy (eval env c) then eval env t else eval env e
    | EFn(ps, body) -> VClosure(ps, body, env)
    | EBegin body -> evalBegin env body
    | ECall(fnExpr, args) -> applyVal (eval env fnExpr) (evalArgs env args)
    | EDef _ -> failwith "def outside begin"

let normal (text: string) =
    let baseEnv =
        [| "+"; "-"; "*"; "/"; "="; "<"; "<="; ">="; "cons"; "car"; "cdr"; "null?"; "pair?" |]
        |> Array.map (fun p -> p, VPrim p)
        |> Map.ofArray
    let ast, _ = parseExpr (tokenize text)
    string (asInt (eval baseEnv ast))
