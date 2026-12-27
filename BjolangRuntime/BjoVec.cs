/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at http://mozilla.org/MPL/2.0/.
 *
 * As a special exception to the Mozilla Public License, version 2.0, if you
 * compile your application source code and portions of this software are
 * embedded into the generated object code or executable form as a normal
 * consequence of the compilation process (such as inline functions,
 * templates, generics, or macros), you may redistribute such embedded portions
 * in such object code or executable form without complying with the source code
 * availability requirements or notice obligations of Section 3 of the MPL 2.0.
 */

using System.Numerics;
using System.Runtime.CompilerServices;
using Bjolang.Runtime.Rrb;

namespace Bjolang.Runtime;

/// <summary>
/// Whole-<c>Vec</c> kernels over numbers, for <c>(std vec)</c>.
/// </summary>
///
/// <remarks>
/// <para>
/// A <c>Vec</c> holds its elements in blocks of at most 32: the head, the
/// leaves of the tree and the tail. Each block is a piece of an array, and goes
/// through a kernel of <see cref="BjoArray"/>.
/// </para>
/// <para>
/// A reduction walks the tree node by node. That is about twice as fast as
/// looking up each leaf from the root (<c>LeafInWalk</c>), which is what the
/// kernels on two <c>Vec</c>s do: the blocks of two <c>Vec</c>s need not line
/// up, so each has its own position.
/// </para>
/// </remarks>
[NonUserCode]
public static class BjoVec {
    static void CheckSameLength<T>(string who, RrbList<T> a, RrbList<T> b) {
        if (a.Count != b.Count)
            throw new ArgumentException($"{who}: the vecs have lengths {a.Count} and {b.Count}, but they must have the same length.");
    }

    static void CheckNotEmpty<T>(string who, RrbList<T> v) {
        if (v.Count == 0)
            throw new InvalidOperationException($"{who}: the vec is empty, so there is no element to start from.");
    }

    // ----- Reductions --------------------------------------------------------

    // What a reduction does with a block that is not empty. A struct, so that
    // the walk is compiled once for each reduction, with the kernel inlined.
    interface IReduction<T, S> {
        S Block(S state, ReadOnlySpan<T> items);
    }

    [NonUserCode]
    readonly struct SumOf<T> : IReduction<T, T> where T : INumber<T> {
        public T Block(T state, ReadOnlySpan<T> items) => state + BjoArray.SumBlock(items);
    }

    [NonUserCode]
    readonly struct MinOf<T> : IReduction<T, T> where T : INumber<T> {
        public T Block(T state, ReadOnlySpan<T> items) => T.Min(state, BjoArray.MinBlock(items));
    }

    [NonUserCode]
    readonly struct MaxOf<T> : IReduction<T, T> where T : INumber<T> {
        public T Block(T state, ReadOnlySpan<T> items) => T.Max(state, BjoArray.MaxBlock(items));
    }

    [NonUserCode]
    readonly struct CountOf<T>(T x) : IReduction<T, int> where T : INumber<T> {
        public int Block(int state, ReadOnlySpan<T> items) => state + BjoArray.CountBlock(items, x);
    }

    static S Reduce<T, S, R>(RrbList<T> v, S state, R by) where R : struct, IReduction<T, S> {
        if (v.HeadLen > 0) state = by.Block(state, new ReadOnlySpan<T>(v.Head, 0, v.HeadLen));
        if (v.Root != null) state = ReduceNode(v.Root, v.Shift, state, by);
        if (v.TailLen > 0) state = by.Block(state, new ReadOnlySpan<T>(v.Tail, 0, v.TailLen));
        return state;
    }

    static S ReduceNode<T, S, R>(Node<T> node, int shift, S state, R by) where R : struct, IReduction<T, S> {
        // A Gap's phantoms hold none of the vec's elements.
        if (node.IsPhantom()) return state;
        if (shift == 0) {
            var leaf = RrbAlgorithm.AsLeaf(node);
            return by.Block(state, new ReadOnlySpan<T>(leaf.Items, 0, leaf.Len));
        }

        var inner = RrbAlgorithm.AsInternal(node);
        var children = new ReadOnlySpan<Node<T>?>(inner.Children, 0, inner.Len);
        if (shift == Constants.RRB_BITS) {
            // The leaves in this loop, and not by a call for each.
            foreach (var child in children) {
                var leaf = RrbAlgorithm.AsLeaf(child!);
                if (!leaf.IsPhantom())
                    state = by.Block(state, new ReadOnlySpan<T>(leaf.Items, 0, leaf.Len));
            }
            return state;
        }
        foreach (var child in children)
            state = ReduceNode(child!, shift - Constants.RRB_BITS, state, by);
        return state;
    }

    /// <summary>The sum of the elements. Zero for an empty vec.</summary>
    public static T Sum<T>(RrbList<T> v) where T : INumber<T> => Reduce(v, T.Zero, new SumOf<T>());

    /// <summary>The least element, by <c>T.Min</c>. Throws for an empty vec.</summary>
    public static T Min<T>(RrbList<T> v) where T : INumber<T> {
        CheckNotEmpty("vec-min", v);
        return Reduce(v, v[0], new MinOf<T>());
    }

    /// <summary>The greatest element, by <c>T.Max</c>. Throws for an empty vec.</summary>
    public static T Max<T>(RrbList<T> v) where T : INumber<T> {
        CheckNotEmpty("vec-max", v);
        return Reduce(v, v[0], new MaxOf<T>());
    }

    /// <summary>How many elements are <c>==</c> to <paramref name="x"/>.</summary>
    public static int Count<T>(RrbList<T> v, T x) where T : INumber<T> => Reduce(v, 0, new CountOf<T>(x));

    /// <summary>The index of the first element <c>==</c> to <paramref name="x"/>,
    /// or -1. Stops at the block that has it.</summary>
    public static int IndexOf<T>(RrbList<T> v, T x) where T : INumber<T> {
        for (int i = 0; i < v.Count;) {
            var items = v.LeafInWalk(i, out _, out var length);
            int at = BjoArray.IndexOfBlock(new ReadOnlySpan<T>(items, 0, length), x);
            if (at >= 0) return i + at;
            i += length;
        }
        return -1;
    }

    /// <summary>The sum of the products of the elements at the same index.</summary>
    public static T Dot<T>(RrbList<T> a, RrbList<T> b) where T : INumber<T> {
        CheckSameLength("vec-dot", a, b);
        T acc = T.Zero;
        var pa = new Position<T>(a);
        var pb = new Position<T>(b);
        for (int left = a.Count; left > 0;) {
            int n = Math.Min(pa.Available(), pb.Available());
            acc += BjoArray.DotBlock(pa.Take(n), pb.Take(n));
            left -= n;
        }
        return acc;
    }

    // ----- New vecs ----------------------------------------------------------

    // What makes the elements of a new block from the block at the same place.
    // Called for the blocks in order.
    interface IBlockMap<T> {
        void Block(ReadOnlySpan<T> items, Span<T> result);
    }

    [NonUserCode]
    readonly struct ScaleBy<T>(T k) : IBlockMap<T> where T : INumber<T> {
        public void Block(ReadOnlySpan<T> items, Span<T> result) => BjoArray.ScaleBlock(items, k, result);
    }

    [NonUserCode]
    struct PlusOther<T>(RrbList<T> other) : IBlockMap<T> where T : INumber<T> {
        Position<T> at = new(other);

        public void Block(ReadOnlySpan<T> items, Span<T> result) {
            while (items.Length > 0) {
                int n = Math.Min(items.Length, at.Available());
                BjoArray.AddBlock(items[..n], at.Take(n), result[..n]);
                items = items[n..];
                result = result[n..];
            }
        }
    }

    // A vec of the same shape as `v`, Gap and size tables included, as
    // `RrbList.Map` makes. `v` is not empty.
    static RrbList<T> MapBlocks<T, M>(RrbList<T> v, M by) where M : struct, IBlockMap<T> {
        var head = MapItems(v.Head, v.HeadLen, ref by);
        var root = v.Root == null ? null : MapNode(v.Root, v.Shift, ref by);
        var tail = MapItems(v.Tail, v.TailLen, ref by);
        return new RrbList<T>(root, tail, v.Count, v.Shift, v.TailLen, head, v.HeadLen, v.Gap);
    }

    static T[] MapItems<T, M>(T[]? items, int length, ref M by) where M : struct, IBlockMap<T> {
        if (length == 0) return Array.Empty<T>();
        var result = new T[length];
        by.Block(new ReadOnlySpan<T>(items, 0, length), result);
        return result;
    }

    static Node<T> MapNode<T, M>(Node<T> node, int shift, ref M by) where M : struct, IBlockMap<T> {
        if (node.IsPhantom()) return node;
        if (shift == 0) {
            var leaf = RrbAlgorithm.AsLeaf(node);
            return new LeafNode<T>(MapItems(leaf.Items, leaf.Len, ref by), leaf.Len, OwnerId.None);
        }

        var inner = RrbAlgorithm.AsInternal(node);
        var children = new Node<T>?[inner.Len];
        for (int i = 0; i < children.Length; i++)
            children[i] = MapNode(inner.Children[i]!, shift - Constants.RRB_BITS, ref by);
        return new InternalNode<T>(children, inner.SizeTable, inner.Len, OwnerId.None);
    }

    /// <summary>A vec of each element times <paramref name="k"/>.</summary>
    public static RrbList<T> Scale<T>(RrbList<T> v, T k) where T : INumber<T> =>
        v.Count == 0 ? v : MapBlocks(v, new ScaleBy<T>(k));

    /// <summary>A vec of the sums of the elements at the same index.</summary>
    public static RrbList<T> Plus<T>(RrbList<T> a, RrbList<T> b) where T : INumber<T> {
        CheckSameLength("vec-plus", a, b);
        return a.Count == 0 ? a : MapBlocks(a, new PlusOther<T>(b));
    }

    // ----- Two vecs at once --------------------------------------------------

    // A place in a vec, for a walk that takes pieces shorter than a block.
    [NonUserCode]
    struct Position<T>(RrbList<T> v) {
        T[] items = Array.Empty<T>();
        int at = 0;
        int end = 0;
        int next = 0; // the index of the element after this block

        // How many elements are left in the block, and at least one: the walk
        // goes on to the next block. The caller has not reached the vec's end.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Available() {
            if (at == end) {
                items = v.LeafInWalk(next, out at, out end);
                next += end - at;
            }
            return end - at;
        }

        // The next `n` elements, at most as many as are available.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<T> Take(int n) {
            var piece = new ReadOnlySpan<T>(items, at, n);
            at += n;
            return piece;
        }
    }
}
