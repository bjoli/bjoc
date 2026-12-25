// AoC 2025 day 11: how many paths lead from "you" to "out", and from "svr" to
// "out" by both "dac" and "fft".
module Paths

open System.Collections.Generic

let normal (text: string) =
    let graph =
        text.TrimEnd().Split '\n'
        |> Array.map (fun l ->
            let p = l.Split ": "
            p[0], p[1].Split ' ')
        |> dict

    let count source target =
        let memo = Dictionary<string, int64>()
        let rec paths node =
            if node = target then 1L
            else
                match memo.TryGetValue node with
                | true, n -> n
                | _ ->
                    let n =
                        match graph.TryGetValue node with
                        | true, outputs -> outputs |> Array.sumBy paths
                        | _ -> 0L
                    memo[node] <- n
                    n
        paths source

    let both =
        count "svr" "dac" * count "dac" "fft" * count "fft" "out"
        + count "svr" "fft" * count "fft" "dac" * count "dac" "out"
    $"""{count "you" "out"} {both}"""

// The devices are numbered, and the outputs of all of them are in one array.
let fast (text: string) =
    let numbers = Dictionary<string, int>()
    let lookup = numbers.GetAlternateLookup<System.ReadOnlySpan<char>>()
    let number (from: int) (till: int) =
        let name = System.MemoryExtensions.AsSpan(text, from, till - from)
        let mutable n = 0
        if not (lookup.TryGetValue(name, &n)) then
            n <- numbers.Count
            lookup.TryAdd(name, n) |> ignore
        n
    let starts = ResizeArray<int>()
    let ends = ResizeArray<int>()
    let outputs = ResizeArray<int>()
    let mutable device = -1
    let mutable from = 0
    for at in 0 .. text.Length - 1 do
        let c = text[at]
        if c = ':' || c = ' ' || c = '\n' then
            if at > from then
                let n = number from at
                while starts.Count <= n do
                    starts.Add 0
                    ends.Add 0
                if c = ':' then
                    device <- n
                    starts[n] <- outputs.Count
                else outputs.Add n
            from <- at + 1
            if c = '\n' then ends[device] <- outputs.Count
    let starts, ends, outputs = starts.ToArray(), ends.ToArray(), outputs.ToArray()
    let memo = Array.zeroCreate<int64> starts.Length
    let rec paths node =
        if memo[node] >= 0L then memo[node]
        else
            let mutable n = 0L
            for k in starts[node] .. ends[node] - 1 do n <- n + paths outputs[k]
            memo[node] <- n
            n
    let count (source: string) (target: string) =
        System.Array.Fill(memo, -1L)
        memo[numbers[target]] <- 1L
        paths numbers[source]
    let both =
        count "svr" "dac" * count "dac" "fft" * count "fft" "out"
        + count "svr" "fft" * count "fft" "dac" * count "dac" "out"
    $"""{count "you" "out"} {both}"""
