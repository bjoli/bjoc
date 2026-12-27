// AoC 2016 day 12: a machine with named registers. Its state is a record that
// each instruction makes anew.
module Machine

open System

type Operand =
    | Register of string
    | Constant of int

type Instruction =
    | Copy of Operand * string
    | Increase of string
    | Decrease of string
    | JumpNotZero of Operand * int

type State = { At: int; Registers: Map<string, int> }

let parseOperand (s: string) =
    match Int32.TryParse s with
    | true, n -> Constant n
    | _ -> Register s

let parseInstruction (line: string) =
    match line.Split ' ' with
    | [| "cpy"; from; into |] -> Copy(parseOperand from, into)
    | [| "inc"; r |] -> Increase r
    | [| "dec"; r |] -> Decrease r
    | [| "jnz"; x; offset |] -> JumpNotZero(parseOperand x, int offset)
    | _ -> failwith line

let value state operand =
    match operand with
    | Register r -> state.Registers[r]
    | Constant n -> n

let step state instruction =
    let next = { state with At = state.At + 1 }
    let change r f = { next with Registers = next.Registers.Add(r, f next.Registers[r]) }
    match instruction with
    | Copy(from, into) -> { next with Registers = next.Registers.Add(into, value state from) }
    | Increase r -> change r (fun n -> n + 1)
    | Decrease r -> change r (fun n -> n - 1)
    | JumpNotZero(x, offset) -> if value state x = 0 then next else { state with At = state.At + offset }

let normal (text: string) =
    let program = text.TrimEnd().Split '\n' |> Array.map parseInstruction
    let rec go state =
        if state.At < program.Length then go (step state program[state.At]) else string state.Registers["a"]
    go { At = 0; Registers = Map [ "a", 0; "b", 0; "c", 0; "d", 0 ] }
