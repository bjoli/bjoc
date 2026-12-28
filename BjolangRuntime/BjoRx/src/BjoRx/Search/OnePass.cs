// Ported in spirit from regex-automata/src/dfa/onepass.rs (rust-lang/regex).
// MIT OR Apache-2.0; see THIRD-PARTY.md.

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BjoRx.Nfa;
using BjoRx.Syntax;

namespace BjoRx.Search;

/// <summary>
/// A deterministic finite automaton for one-pass regexes that computes both the
/// match span and all explicit capture group slots in a single forward pass.
/// Anchored searches only; used by the meta engine once a match start is known
/// (or directly for anchored patterns).
/// </summary>
/// <remarks>
/// <para>
/// Each DFA state corresponds to an ordered set of NFA states. On any byte
/// equivalence class, a state is one-pass if every NFA transition matching that
/// class carries the exact same look-around requirements and capture-slot mask.
/// </para>
/// <para>
/// Transition entry layout (64-bit <see cref="ulong"/>):
/// <list type="bullet">
///   <item>Bits 0..31: explicit capture slot mask (bit <c>k</c> sets slot <c>k + 2</c>).</item>
///   <item>Bits 32..33: required <see cref="Look"/> assertions (<c>Start=1, End=2</c>).</item>
///   <item>Bit 34: <c>MatchWins</c> (1 when a match at the current state has higher priority than consuming the byte).</item>
///   <item>Bits 35..63: next DFA state index (0 = dead).</item>
/// </list>
/// </para>
/// </remarks>
[NonUserCode]
public sealed class OnePass
{
    private const int MaxExplicitSlots = 32;
    private const int DefaultSizeLimitBytes = 2 * (1 << 20);
    private const ulong LooksMask = 0x3UL;
    private const int LooksShift = 32;
    private const ulong MatchWinsBit = 1UL << 34;
    private const int NextStateShift = 35;
    private const ulong HasMatchBit = 1UL << 35;

    private readonly NFA _nfa;
    private readonly byte[] _classTable;
    private readonly int _stride;
    private readonly int _stride2;
    private readonly int _explicitSlotCount;
    private readonly ulong[] _table;
    private readonly ulong[] _patternEpsilons;
    private readonly int _startState;

    private OnePass(
        NFA nfa,
        byte[] classTable,
        int stride,
        int stride2,
        int explicitSlotCount,
        ulong[] table,
        ulong[] patternEpsilons,
        int startState)
    {
        _nfa = nfa;
        _classTable = classTable;
        _stride = stride;
        _stride2 = stride2;
        _explicitSlotCount = explicitSlotCount;
        _table = table;
        _patternEpsilons = patternEpsilons;
        _startState = startState;
    }

    public NFA Nfa => _nfa;

    public int StateCount => _patternEpsilons.Length;

    /// <summary>
    /// Attempts to build a one-pass DFA for <paramref name="nfa"/>.
    /// Returns <see langword="null"/> if the NFA is not one-pass, has more than
    /// 32 explicit capture slots, or exceeds <paramref name="sizeLimitBytes"/>.
    /// </summary>
    public static OnePass? TryBuild(NFA nfa, int sizeLimitBytes = DefaultSizeLimitBytes)
    {
        if (nfa.IsReverse) return null;
        int totalSlots = nfa.GroupInfo.SlotLength;
        if (totalSlots < 2) return null;
        int explicitSlots = totalSlots - 2;
        if (explicitSlots > MaxExplicitSlots) return null;

        var classes = nfa.ByteClasses;
        int classCount = classes.Eoi; // byte classes 0..Eoi-1 (EOI is stored in _patternEpsilons)
        int stride = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, classCount));
        int stride2 = BitOperations.Log2((uint)stride);
        int maxStates = Math.Max(2, sizeLimitBytes / ((stride + 1) * sizeof(ulong)));

        var builder = new Builder(nfa, classes, classCount, stride, maxStates);
        return builder.Build(stride2, explicitSlots);
    }

    /// <summary>
    /// Runs an anchored search on <paramref name="input"/> and writes capture slots
    /// into <paramref name="slots"/> (unmatched slots are set to -1).
    /// Returns <see langword="true"/> if a match was found.
    /// </summary>
    public bool SearchSlots(in Input input, Span<int> slots)
    {
        if (slots.Length < 2)
        {
            throw new ArgumentException("room for at least group 0's two slots is needed", nameof(slots));
        }
        if (TrySearchSlotsAnchored(input, slots))
        {
            int tailStart = 2 + Math.Min(_explicitSlotCount, slots.Length - 2);
            if (tailStart < slots.Length) slots[tailStart..].Fill(-1);
            return true;
        }
        slots.Fill(-1);
        return false;
    }

    /// <summary>
    /// Anchored one-pass search that leaves <paramref name="slots"/> untouched on
    /// miss (used by prefilter-driven loops to avoid clearing slots on rejected candidates).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TrySearchSlotsAnchored(in Input input, Span<int> slots)
    {
        if (input.IsDone) return false;

        var haystack = input.Haystack.Span;
        int start = input.Start;
        int end = input.End;
        int hayLen = haystack.Length;
        int explicitLen = Math.Min(_explicitSlotCount, slots.Length - 2);
        Span<int> scratch = stackalloc int[explicitLen];
        scratch.Fill(-1);

        ref ulong tableRef = ref MemoryMarshal.GetArrayDataReference(_table);
        ref ulong patRef = ref MemoryMarshal.GetArrayDataReference(_patternEpsilons);
        ref byte classRef = ref MemoryMarshal.GetArrayDataReference(_classTable);
        ref byte hayRef = ref haystack.IsEmpty ? ref Unsafe.NullRef<byte>() : ref MemoryMarshal.GetReference(haystack);

        int stride2 = _stride2;
        int sid = _startState;
        int matchEnd = -1;
        bool utf8Empty = _nfa.HasEmpty && _nfa.IsUtf8;
        bool reachedEnd = true;

        for (int at = start; at < end; at++)
        {
            byte b = Unsafe.Add(ref hayRef, (nint)(uint)at);
            int cls = Unsafe.Add(ref classRef, (nint)(uint)b);
            ulong trans = Unsafe.Add(ref tableRef, (nint)(uint)((sid << stride2) + cls));
            int nextSid = (int)(trans >> NextStateShift);
            bool matchWins = (trans & MatchWinsBit) != 0;

            ulong pe = Unsafe.Add(ref patRef, (nint)(uint)sid);
            if ((pe & HasMatchBit) != 0 && LooksHold(pe, at, hayLen))
            {
                if (!utf8Empty || at > start || input.IsCharBoundary(at))
                {
                    matchEnd = at;
                    CommitMatch(scratch, slots, (uint)pe, at);
                    if (matchWins || input.Earliest)
                    {
                        reachedEnd = false;
                        break;
                    }
                }
            }

            if (nextSid == 0 || !LooksHold(trans, at, hayLen))
            {
                reachedEnd = false;
                break;
            }
            ApplySlots(scratch, (uint)trans, at);
            sid = nextSid;
        }

        if (reachedEnd)
        {
            ulong pe = Unsafe.Add(ref patRef, (nint)(uint)sid);
            if ((pe & HasMatchBit) != 0 && LooksHold(pe, end, hayLen))
            {
                if (!utf8Empty || end > start || input.IsCharBoundary(end))
                {
                    matchEnd = end;
                    CommitMatch(scratch, slots, (uint)pe, end);
                }
            }
        }

        if (matchEnd < 0) return false;
        slots[0] = start;
        slots[1] = matchEnd;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool LooksHold(ulong entry, int at, int hayLen)
    {
        uint looks = (uint)((entry >> LooksShift) & LooksMask);
        if (looks == 0) return true;
        if ((looks & (uint)Look.Start) != 0 && at != 0) return false;
        if ((looks & (uint)Look.End) != 0 && at != hayLen) return false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ApplySlots(Span<int> scratch, uint mask, int at)
    {
        if (mask == 0) return;
        ref int sRef = ref MemoryMarshal.GetReference(scratch);
        int len = scratch.Length;
        while (mask != 0)
        {
            int bit = BitOperations.TrailingZeroCount(mask);
            if (bit < len) Unsafe.Add(ref sRef, (nint)(uint)bit) = at;
            mask &= mask - 1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CommitMatch(Span<int> scratch, Span<int> slots, uint matchMask, int at)
    {
        int len = scratch.Length;
        if (len == 0) return;
        ref int src = ref MemoryMarshal.GetReference(scratch);
        ref int dst = ref Unsafe.Add(ref MemoryMarshal.GetReference(slots), 2);
        for (int i = 0; i < len; i++)
        {
            Unsafe.Add(ref dst, (nint)(uint)i) = Unsafe.Add(ref src, (nint)(uint)i);
        }
        while (matchMask != 0)
        {
            int bit = BitOperations.TrailingZeroCount(matchMask);
            if (bit < len) Unsafe.Add(ref dst, (nint)(uint)bit) = at;
            matchMask &= matchMask - 1;
        }
    }

    [NonUserCode]
    private sealed class Builder
    {
        private readonly NFA _nfa;
        private readonly ByteClasses _classes;
        private readonly int _classCount;
        private readonly int _stride;
        private readonly int _maxStates;
        private readonly byte[] _representatives;

        private readonly Dictionary<StateKey, int> _stateIds = new();
        private readonly List<int[]> _stateNfaLists = [];
        private readonly List<ulong> _table = [];
        private readonly List<ulong> _patternEpsilons = [];

        public Builder(NFA nfa, ByteClasses classes, int classCount, int stride, int maxStates)
        {
            _nfa = nfa;
            _classes = classes;
            _classCount = classCount;
            _stride = stride;
            _maxStates = maxStates;
            _representatives = new byte[classCount];
            int idx = 0;
            foreach (byte rep in classes.Representatives())
            {
                if (idx < classCount) _representatives[idx++] = rep;
            }
        }

        public OnePass? Build(int stride2, int explicitSlots)
        {
            // State 0 is always the dead state.
            AddDeadState();

            int startSid = GetOrAddState([_nfa.StartAnchored]);
            if (startSid < 0) return null;

            // Per-state scratch buffers reused across all DFA states.
            var classTargets = new List<int>[_classCount];
            for (int c = 0; c < _classCount; c++) classTargets[c] = [];
            var classMeta = new ulong[_classCount]; // (looks << 32) | slots | (matchWins ? MatchWinsBit : 0)
            var classHas = new bool[_classCount];
            var seenInClass = new HashSet<int>();
            var stack = new Stack<EpsilonFrame>();
            var visitedStamp = new int[_nfa.States.Length];
            var visitedLooks = new ushort[_nfa.States.Length];
            int stamp = 0;

            var queue = new Queue<int>();
            queue.Enqueue(startSid);

            while (queue.Count > 0)
            {
                int dfaSid = queue.Dequeue();
                int[] nfaStates = _stateNfaLists[dfaSid];

                Array.Clear(classHas);
                for (int c = 0; c < _classCount; c++) classTargets[c].Clear();

                ulong patternEps = 0;
                bool seenMatch = false;
                bool stopExploring = false;
                stamp++;

                foreach (int rootNfa in nfaStates)
                {
                    if (stopExploring) break;
                    stack.Clear();
                    stack.Push(new EpsilonFrame(rootNfa, 0, 0));

                    while (stack.Count > 0)
                    {
                        var frame = stack.Pop();
                        int nsid = frame.NfaState;
                        ushort looks = frame.Looks;
                        uint slots = frame.Slots;

                        if (visitedStamp[nsid] == stamp)
                        {
                            // Same NFA state reached twice in one DFA state:
                            // if both paths are unconditional, the earlier path wins (leftmost-first);
                            // if either is conditional on a look-around, bail out to avoid ambiguity.
                            if (visitedLooks[nsid] == 0 && looks == 0) continue;
                            return null;
                        }
                        visitedStamp[nsid] = stamp;
                        visitedLooks[nsid] = looks;

                        ref readonly var st = ref _nfa.States[nsid];
                        switch (st.Kind)
                        {
                            case StateKind.Fail:
                                break;

                            case StateKind.Match:
                                if (seenMatch)
                                {
                                    // A second distinct match path (after a conditional match) cannot fit in one PatternEpsilons entry.
                                    return null;
                                }
                                seenMatch = true;
                                patternEps = HasMatchBit | ((ulong)looks << LooksShift) | slots;
                                if (looks == 0)
                                {
                                    // Unconditional match shadows all lower-priority alternatives in leftmost-first order.
                                    stopExploring = true;
                                    stack.Clear();
                                }
                                break;

                            case StateKind.Look:
                                stack.Push(new EpsilonFrame(st.Next, (ushort)(looks | (ushort)st.Look), slots));
                                break;

                            case StateKind.Capture:
                                uint nextSlots = st.Slot >= 2 ? (slots | (1u << (st.Slot - 2))) : slots;
                                stack.Push(new EpsilonFrame(st.Next, looks, nextSlots));
                                break;

                            case StateKind.BinaryUnion:
                                stack.Push(new EpsilonFrame(st.Alt2, looks, slots));
                                stack.Push(new EpsilonFrame(st.Alt1, looks, slots));
                                break;

                            case StateKind.Union:
                                var alts = st.Alternates;
                                for (int k = alts.Length - 1; k >= 0; k--)
                                {
                                    stack.Push(new EpsilonFrame(alts[k], looks, slots));
                                }
                                break;

                            case StateKind.ByteRange:
                                if (!AddRangeTransition(st.Trans, looks, slots, seenMatch, classHas, classMeta, classTargets))
                                {
                                    return null;
                                }
                                break;

                            case StateKind.Sparse:
                                foreach (var t in st.Transitions)
                                {
                                    if (!AddRangeTransition(t, looks, slots, seenMatch, classHas, classMeta, classTargets))
                                    {
                                        return null;
                                    }
                                }
                                break;
                        }
                    }
                }

                _patternEpsilons[dfaSid] = patternEps;
                int rowBase = dfaSid * _stride;

                for (int c = 0; c < _classCount; c++)
                {
                    if (!classHas[c]) continue;
                    var targets = classTargets[c];
                    int[] nextNfaList;
                    if (targets.Count == 1)
                    {
                        nextNfaList = [targets[0]];
                    }
                    else
                    {
                        seenInClass.Clear();
                        var dedup = new List<int>(targets.Count);
                        foreach (int t in targets)
                        {
                            if (seenInClass.Add(t)) dedup.Add(t);
                        }
                        nextNfaList = dedup.ToArray();
                    }

                    bool isNew = !_stateIds.ContainsKey(new StateKey(nextNfaList));
                    int nextDfaSid = GetOrAddState(nextNfaList);
                    if (nextDfaSid < 0) return null;
                    if (isNew) queue.Enqueue(nextDfaSid);

                    _table[rowBase + c] = ((ulong)(uint)nextDfaSid << NextStateShift) | classMeta[c];
                }
            }

            return new OnePass(
                _nfa,
                _classes.Table,
                _stride,
                stride2,
                explicitSlots,
                _table.ToArray(),
                _patternEpsilons.ToArray(),
                startSid);
        }

        private bool AddRangeTransition(
            Transition t,
            ushort looks,
            uint slots,
            bool matchWins,
            bool[] classHas,
            ulong[] classMeta,
            List<int>[] classTargets)
        {
            ulong meta = (matchWins ? MatchWinsBit : 0UL) | ((ulong)looks << LooksShift) | slots;
            int startClass = _classes.Get(t.Start);
            int endClass = _classes.Get(t.End);
            for (int c = startClass; c <= endClass; c++)
            {
                if (!classHas[c])
                {
                    classHas[c] = true;
                    classMeta[c] = meta;
                    classTargets[c].Add(t.Next);
                }
                else
                {
                    // One-pass invariant: every NFA transition on class `c` must agree
                    // on its look-around requirements, capture slots, and match-wins priority.
                    if (classMeta[c] != meta) return false;
                    classTargets[c].Add(t.Next);
                }
            }
            return true;
        }

        private void AddDeadState()
        {
            _stateNfaLists.Add([]);
            _patternEpsilons.Add(0);
            for (int i = 0; i < _stride; i++) _table.Add(0);
        }

        private int GetOrAddState(int[] nfaStates)
        {
            var key = new StateKey(nfaStates);
            if (_stateIds.TryGetValue(key, out int existing)) return existing;
            int id = _stateNfaLists.Count;
            if (id >= _maxStates) return -1;
            _stateIds.Add(key, id);
            _stateNfaLists.Add(nfaStates);
            _patternEpsilons.Add(0);
            for (int i = 0; i < _stride; i++) _table.Add(0);
            return id;
        }

        [NonUserCode]
        private readonly record struct EpsilonFrame(int NfaState, ushort Looks, uint Slots);

        [NonUserCode]
        private readonly struct StateKey(int[] states) : IEquatable<StateKey>
        {
            private readonly int[] _states = states;

            public bool Equals(StateKey other) => _states.AsSpan().SequenceEqual(other._states);

            public override bool Equals(object? obj) => obj is StateKey other && Equals(other);

            public override int GetHashCode()
            {
                var hc = new HashCode();
                foreach (int s in _states) hc.Add(s);
                return hc.ToHashCode();
            }
        }
    }
}
