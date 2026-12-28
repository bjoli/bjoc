// Ported in spirit from regex-automata/src/nfa/backtrack.rs (rust-lang/regex).
// MIT OR Apache-2.0; see THIRD-PARTY.md.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BjoRx.Nfa;

namespace BjoRx.Search;

/// <summary>
/// A bounded-memory backtracking NFA engine for capture extraction.
/// Uses a visited bitset over <c>(offset, state)</c> pairs so every search
/// runs in strictly O(span * states) linear time when the span fits within
/// <see cref="VisitedCapacityBytes"/>.
/// </summary>
[NonUserCode]
public sealed class BoundedBacktracker
{
    public const int DefaultVisitedCapacityBytes = 256 * 1024;

    private readonly NFA _nfa;
    private readonly int _stateCount;
    private readonly int _maxSpanLength;

    public BoundedBacktracker(NFA nfa, int visitedCapacityBytes = DefaultVisitedCapacityBytes)
    {
        if (nfa.IsReverse) throw new ArgumentException("the BoundedBacktracker runs forward NFAs only", nameof(nfa));
        _nfa = nfa;
        _stateCount = nfa.States.Length;
        long maxBits = (long)visitedCapacityBytes * 8;
        _maxSpanLength = _stateCount == 0 ? 0 : (int)Math.Min(int.MaxValue - 1, maxBits / _stateCount) - 1;
    }

    public NFA Nfa => _nfa;

    public int MaxSpanLength => _maxSpanLength;

    public Cache CreateCache() => new();

    /// <summary>
    /// Attempts to run the bounded backtracker on <paramref name="input"/>.
    /// Returns <see langword="false"/> if the input span exceeds the visited
    /// capacity (caller should fall back to <see cref="PikeVM"/>); otherwise
    /// sets <paramref name="matched"/> and populates <paramref name="slots"/>.
    /// </summary>
    public bool TrySearchSlots(Cache cache, in Input input, Span<int> slots, out bool matched)
    {
        if (slots.Length < 2)
        {
            throw new ArgumentException("room for at least group 0's two slots is needed", nameof(slots));
        }
        int spanLen = Math.Max(0, input.End - input.Start);
        if (spanLen > _maxSpanLength)
        {
            matched = false;
            return false;
        }

        slots.Fill(-1);
        if (input.IsDone)
        {
            matched = false;
            return true;
        }

        bool anchored = input.Anchored == Anchored.Yes || _nfa.IsAlwaysStartAnchored;
        bool utf8Empty = _nfa.HasEmpty && _nfa.IsUtf8;
        int start = input.Start;
        int end = input.End;
        var haystack = input.Haystack.Span;

        int totalBits = (spanLen + 1) * _stateCount;
        int wordsNeeded = (totalBits + 63) >> 6;
        ulong[] visited = cache.PrepareVisited(wordsNeeded);

        if (anchored)
        {
            if (Backtrack(cache, visited, haystack, start, start, end, slots, utf8Empty, input))
            {
                matched = true;
                return true;
            }
            slots.Fill(-1);
            matched = false;
            return true;
        }

        // Unanchored search: try each start offset in order (skipping mid-scalar
        // offsets when an empty match could land there).
        for (int at = start; at <= end; at++)
        {
            if (Backtrack(cache, visited, haystack, start, at, end, slots, utf8Empty, input))
            {
                matched = true;
                return true;
            }
            if (at == end) break;
        }
        slots.Fill(-1);
        matched = false;
        return true;
    }

    private bool Backtrack(
        Cache cache,
        ulong[] visited,
        ReadOnlySpan<byte> haystack,
        int baseStart,
        int startAt,
        int end,
        Span<int> slots,
        bool utf8Empty,
        in Input input)
    {
        var stack = cache.Stack;
        stack.Clear();
        var states = _nfa.States;
        int stateCount = _stateCount;
        int hayLen = haystack.Length;
        ref ulong visRef = ref MemoryMarshal.GetArrayDataReference(visited);
        ref byte hayRef = ref haystack.IsEmpty ? ref Unsafe.NullRef<byte>() : ref MemoryMarshal.GetReference(haystack);

        int sid = _nfa.StartAnchored;
        int at = startAt;

        while (true)
        {
            // Step forward along deterministic / first-alternative chain without stack traffic.
            while (true)
            {
                int bitIndex = (at - baseStart) * stateCount + sid;
                int word = bitIndex >> 6;
                ulong mask = 1UL << (bitIndex & 63);
                ref ulong visWord = ref Unsafe.Add(ref visRef, (nint)(uint)word);
                if ((visWord & mask) != 0) break;
                visWord |= mask;

                ref readonly var st = ref states[sid];
                switch (st.Kind)
                {
                    case StateKind.Match:
                        if (!utf8Empty || at > startAt || input.IsCharBoundary(at))
                        {
                            return true;
                        }
                        goto BacktrackPop;

                    case StateKind.Fail:
                        goto BacktrackPop;

                    case StateKind.ByteRange:
                        if (at < end && st.Trans.Matches(Unsafe.Add(ref hayRef, (nint)(uint)at)))
                        {
                            at++;
                            sid = st.Trans.Next;
                            continue;
                        }
                        goto BacktrackPop;

                    case StateKind.Sparse:
                        if (at < end)
                        {
                            int next = SparseNext(st.Transitions, Unsafe.Add(ref hayRef, (nint)(uint)at));
                            if (next >= 0)
                            {
                                at++;
                                sid = next;
                                continue;
                            }
                        }
                        goto BacktrackPop;

                    case StateKind.Look:
                        if (PikeVM.LookMatches(st.Look, haystack, at))
                        {
                            sid = st.Next;
                            continue;
                        }
                        goto BacktrackPop;

                    case StateKind.Capture:
                        if (st.Slot < slots.Length)
                        {
                            stack.Push(new Frame(true, st.Slot, slots[st.Slot]));
                            slots[st.Slot] = at;
                        }
                        sid = st.Next;
                        continue;

                    case StateKind.BinaryUnion:
                        stack.Push(new Frame(false, st.Alt2, at));
                        sid = st.Alt1;
                        continue;

                    case StateKind.Union:
                        var alts = st.Alternates;
                        if (alts.Length == 0) goto BacktrackPop;
                        for (int i = alts.Length - 1; i >= 1; i--)
                        {
                            stack.Push(new Frame(false, alts[i], at));
                        }
                        sid = alts[0];
                        continue;
                }
            }

        BacktrackPop:
            bool poppedStep = false;
            while (stack.Count > 0)
            {
                var frame = stack.Pop();
                if (frame.Restore)
                {
                    slots[frame.SidOrSlot] = frame.Offset;
                }
                else
                {
                    sid = frame.SidOrSlot;
                    at = frame.Offset;
                    poppedStep = true;
                    break;
                }
            }
            if (!poppedStep) return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SparseNext(Transition[] transitions, byte b)
    {
        for (int i = 0; i < transitions.Length; i++)
        {
            ref readonly var t = ref transitions[i];
            if (b < t.Start) return -1;
            if (b <= t.End) return t.Next;
        }
        return -1;
    }

    [NonUserCode]
    internal readonly record struct Frame(bool Restore, int SidOrSlot, int Offset);

    [NonUserCode]
    public sealed class Cache
    {
        private ulong[] _visited = [];
        internal readonly Stack<Frame> Stack = new(64);

        internal ulong[] PrepareVisited(int wordsNeeded)
        {
            if (_visited.Length < wordsNeeded)
            {
                _visited = new ulong[Math.Max(wordsNeeded, Math.Max(64, _visited.Length * 2))];
            }
            else
            {
                Array.Clear(_visited, 0, wordsNeeded);
            }
            return _visited;
        }
    }
}
