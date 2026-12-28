# Small tasks in Bjolang and F#

Each task is written in Bjolang and in F#, as one would normally write it. The
first nine are also written in both as fast as it gets without SIMD. All versions
of a task use the same algorithm, and take the input text and return the answer.

- **Normal is slower than fast by more than in F#:** something for the optimizer.
- **Fast is slower than the fast F#:** something for the code generator or the runtime.
- **Normal is longer than the F#, or fast is ugly:** a function or a form is missing.

```sh
./run.py            # builds, checks that the answers agree, and times
./run.py -n 5 grid
```

| task | from | what it is about |
|---|---|---|
| grid | AoC 2025 day 4 | a grid and its neighbours |
| ranges | AoC 2025 day 5 | parsing, searching, folding |
| circuits | AoC 2025 day 8 | sorting half a million longs, union-find |
| calculator | another puzzle | strings, sets, breadth-first search |
| digits | AoC 2025 day 3 | finding the largest, many short loops |
| columns | AoC 2025 day 6 | text by row and by column |
| paths | AoC 2025 day 11 | maps with string keys, memoised recursion |
| instructions | AoC 2024 day 3 | a regular expression with groups; `scan` is the same with `(std scan)` |
| updates | AoC 2024 day 5 | a set of pairs, sorting by a function |
| words | - | counting strings, sorting by two keys |
| orders | - | records, grouping and summing |
| formulas | - | a union: parsing, rewriting and evaluating a tree |
| life | - | sets of tuples, counting neighbours |
| route | AoC 2021 day 15 | a priority queue; `persistent` is the same with a persistent queue and set |
| machine | AoC 2016 day 12 | a record made anew at each step, a small map |
| clusters | - | records of doubles, the nearest of a few, grouping |
| queens | - | recursion over short lists |
| collatz | - | lazy sequences |
| spelling | - | edit distance: a fold that makes a row from a row |
| orderbook | - | limit order book: ordered maps (min/max/update/remove) and FIFO price levels |
| interp | - | small functional interpreter: S-expressions, closures, environments, ADTs |
| unicode | - | multilingual UTF-8: case-lowering, scalar & grapheme counting, word tallying |
