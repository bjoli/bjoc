// How often each word is in a text. The ten most frequent, and on a tie the
// first in the alphabet.
module Words

let normal (text: string) =
    text.ToLowerInvariant().Split ' '
    |> Array.countBy id
    |> Array.sortBy (fun (w, n) -> -n, w)
    |> Array.take 10
    |> Array.map (fun (w, n) -> $"{w}={n}")
    |> String.concat " "
