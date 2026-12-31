// The steps and the jumps back in the IL of an assembly's methods whose names
// begin with `step`: dotnet fsi loop_steps.fsx FILE.dll
//
// Prints `NAME inplace=A moved=B back=C` for each method:
// - inplace: `x = x + k`, `x = k + x` and `x = x - k`, k a constant;
// - moved: the same stored in another local;
// - back: jumps to an earlier instruction.
open System
open System.Reflection
open System.Reflection.Emit

let ops =
    typeof<OpCodes>.GetFields()
    |> Array.map (fun f -> f.GetValue null :?> OpCode)
    |> Array.map (fun o -> o.Value, o)
    |> dict

/// Each instruction's offset, name and operand; a jump's operand is its target.
let read (code: byte[]) =
    let found = ResizeArray<int * string * int>()
    let mutable i = 0
    while i < code.Length do
        let at = i
        let wide = code[i] = 0xFEuy
        let key = if wide then BitConverter.ToInt16([| code[i + 1]; code[i] |], 0) else int16 code[i]
        i <- i + (if wide then 2 else 1)
        let op = ops[key]
        let size, operand =
            match op.OperandType with
            | OperandType.InlineNone -> 0, 0
            | OperandType.ShortInlineBrTarget -> 1, i + 1 + int (sbyte code[i])
            | OperandType.InlineBrTarget -> 4, i + 4 + BitConverter.ToInt32(code, i)
            | OperandType.ShortInlineI
            | OperandType.ShortInlineVar -> 1, int code[i]
            | OperandType.InlineVar -> 2, int (BitConverter.ToUInt16(code, i))
            | OperandType.InlineI8
            | OperandType.InlineR -> 8, 0
            | OperandType.InlineSwitch -> 4 + 4 * BitConverter.ToInt32(code, i), 0
            | _ -> 4, 0
        i <- i + size
        found.Add(at, op.Name, operand)
    found.ToArray()

/// The local that `ldloc` or `stloc`, as `prefix` says, names.
let local (prefix: string) (_, name: string, operand) =
    if not (name.StartsWith prefix) then None
    else
        match Int32.TryParse(name.Substring(name.LastIndexOf '.' + 1)) with
        | true, n -> Some n
        | _ -> Some operand

let assembly = Assembly.LoadFrom(IO.Path.GetFullPath fsi.CommandLineArgs[1])
for t in assembly.GetTypes() do
    for m in t.GetMethods(BindingFlags.Static ||| BindingFlags.Public ||| BindingFlags.NonPublic) do
        if m.Name.StartsWith "step" && not (isNull (m.GetMethodBody())) then
            let code = read (m.GetMethodBody().GetILAsByteArray())
            let steps =
                code
                |> Array.windowed 4
                |> Array.choose (fun w ->
                    let name (_, n: string, _) = n
                    let constant at = (name w[at]).StartsWith "ldc.i4"
                    match local "ldloc" w[0], local "ldloc" w[1], name w[2], local "stloc" w[3] with
                    | Some x, _, ("add" | "sub"), Some y when constant 1 -> Some(x = y)
                    | _, Some x, "add", Some y when constant 0 -> Some(x = y)
                    | _ -> None)
            let back = code |> Array.filter (fun (at, name, target) -> name.StartsWith "b" && name <> "box" && name <> "break" && target <= at && target >= 0)
            printfn "%s inplace=%d moved=%d back=%d" m.Name (steps |> Array.filter id |> Array.length) (steps |> Array.filter not |> Array.length) back.Length
