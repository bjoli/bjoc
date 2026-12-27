/*
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Runtime.CompilerServices;

namespace Bjolang.Runtime.Rrb;

/// <summary>
/// The leaves of a list of at most a given number of items, as they are made.
/// </summary>
/// <remarks>
/// Each leaf is made when the list reaches it, as long as it will be when the
/// list is full, so a full list takes the arrays as they are. A list that
/// stops early copies its last leaf. The list has the layout RrbBuilder
/// gives: the first leaf is the head, the last is the tail, and the tree
/// between them is dense.
/// </remarks>
[NonUserCode]
internal sealed class RrbLengthLeaves<T>
{
    // Leaves there is room for at first, however great the length is.
    private const int FirstRoom = 1024;

    internal readonly int Length;
    private T[][] _leaves;

    internal RrbLengthLeaves(int length)
    {
        Length = Math.Max(length, 0);
        _leaves = new T[Math.Min(LeavesFor(Length), FirstRoom)][];
    }

    private static int LeavesFor(int count) => (int)(((long)count + Constants.RRB_MASK) >> Constants.RRB_BITS);

    // The leaf after the first `count` items, which fill whole leaves. One
    // with no room when the list is full.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal T[] Next(int count)
    {
        if (count >= Length) return [];
        var index = count >> Constants.RRB_BITS;
        if (index == _leaves.Length)
            Array.Resize(ref _leaves, (int)Math.Min((long)index * 2, LeavesFor(Length)));
        var leaf = new T[Math.Min(Constants.RRB_BRANCHING, Length - count)];
        _leaves[index] = leaf;
        return leaf;
    }

    // The first `count` items as a list, which takes the leaves.
    internal RrbList<T> ToList(int count)
    {
        if (count == 0) return RrbList<T>.Empty;
        var leaves = _leaves;
        var last = LeavesFor(count) - 1;
        var tail = leaves[last];
        var tailLen = count - (last << Constants.RRB_BITS);
        if (tail.Length != tailLen) tail = tail.AsSpan(0, tailLen).ToArray();

        switch (last)
        {
            case 0:
                return new RrbList<T>(null, tail, count, 0, tailLen);
            case 1:
                return new RrbList<T>(LeafOf(leaves[0]), tail, count, 0, tailLen);
        }

        var level = new Node<T>?[last - 1];
        for (var i = 0; i < level.Length; i++) level[i] = LeafOf(leaves[i + 1]);

        var shift = 0;
        while (level.Length > 1)
        {
            var parents = new Node<T>?[LeavesFor(level.Length)];
            for (var i = 0; i < parents.Length; i++)
            {
                var from = i << Constants.RRB_BITS;
                var len = Math.Min(Constants.RRB_BRANCHING, level.Length - from);
                parents[i] = new InternalNode<T>(level.AsSpan(from, len).ToArray(), null, len, OwnerId.None);
            }

            level = parents;
            shift += Constants.RRB_BITS;
        }

        return new RrbList<T>(level[0], tail, count, shift, tailLen, leaves[0], Constants.RRB_BRANCHING, 0);
    }

    private static LeafNode<T> LeafOf(T[] items) => new(items, Constants.RRB_BRANCHING, OwnerId.None);
}

/// <summary>
/// The accumulator of <c>(vecing x #:length n)</c>: a list of at most n items
/// as it is made.
/// </summary>
/// <remarks>
/// A struct that each step returns anew, so that the loop keeps the leaf and
/// the count in registers. With them in an object a step takes about twice as
/// long. Only the last one returned is to be used.
/// </remarks>
[NonUserCode]
public readonly struct RrbLengthAccumulator<T>
{
    private readonly RrbLengthLeaves<T> _leaves;
    private readonly T[] _leaf;
    private readonly int _count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private RrbLengthAccumulator(RrbLengthLeaves<T> leaves, T[] leaf, int count)
    {
        _leaves = leaves;
        _leaf = leaf;
        _count = count;
    }

    internal static RrbLengthAccumulator<T> Make(int length)
    {
        var leaves = new RrbLengthLeaves<T>(length);
        return new RrbLengthAccumulator<T>(leaves, leaves.Next(0), 0);
    }

    internal bool IsFull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _count >= _leaves.Length;
    }

    // Raises IndexOutOfRangeException when it is full: the leaf has no room.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal RrbLengthAccumulator<T> Add(T item)
    {
        var leaves = _leaves;
        var leaf = _leaf;
        var count = _count;
        leaf[count & Constants.RRB_MASK] = item;
        count++;
        if ((count & Constants.RRB_MASK) == 0) leaf = leaves.Next(count);
        return new RrbLengthAccumulator<T>(leaves, leaf, count);
    }

    internal RrbList<T> ToList() => _leaves.ToList(_count);
}

/// <summary>The operations of <see cref="RrbLengthAccumulator{T}"/>, for the prelude.</summary>
[NonUserCode]
public static class RrbLengthModule
{
    public static RrbLengthAccumulator<T> Make<T>(int length) => RrbLengthAccumulator<T>.Make(length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static RrbLengthAccumulator<T> Add<T>(RrbLengthAccumulator<T> acc, T item) => acc.Add(item);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsFull<T>(RrbLengthAccumulator<T> acc) => acc.IsFull;

    public static RrbList<T> ToList<T>(RrbLengthAccumulator<T> acc) => acc.ToList();
}
