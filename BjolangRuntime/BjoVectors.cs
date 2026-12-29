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

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Bjolang.Runtime;

/// <summary>
/// Helpers for the vector loops that the compiler writes. See
/// <c>Codegen.emitVectorLoop</c>.
/// </summary>
[NonUserCode]
public static class BjoVectors
{
    /// <summary>
    /// The bits of <paramref name="count"/> elements from
    /// <paramref name="index"/> in a valid bitmap: bit 0 for element
    /// <paramref name="index"/>. All bits are set when the bitmap is empty,
    /// because then no element is None.
    /// </summary>
    /// <remarks>
    /// <paramref name="count"/> is at most 8, so the bits are in two bytes at
    /// most. The caller makes sure that the bitmap holds a bit for each
    /// element.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Bits(ReadOnlySpan<byte> bitmap, int index, int count)
    {
        int all = (1 << count) - 1;
        if (bitmap.Length == 0) return all;
        int at = index >> 3;
        int word = bitmap[at];
        if (at + 1 < bitmap.Length) word |= bitmap[at + 1] << 8;
        return (word >> (index & 7)) & all;
    }

    /// <summary>
    /// A vector with all bits set in the lanes whose bit is set in
    /// <paramref name="bits"/>, and no bits set in the others: bit 0 for lane
    /// 0. A vector and'ed with it keeps the lanes of the bits.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<T> Lanes<T>(int bits)
    {
        if (Vector256<T>.Count == 4)
        {
            var lanes = Vector256.Create(1L, 2L, 4L, 8L);
            return Vector256.Equals(Vector256.Create((long)bits) & lanes, lanes).As<long, T>();
        }
        else
        {
            var lanes = Vector256.Create(1, 2, 4, 8, 16, 32, 64, 128);
            return Vector256.Equals(Vector256.Create(bits) & lanes, lanes).As<int, T>();
        }
    }

    // The lanes that each set of 8 bits keeps: 8 lane numbers for each, those
    // of the bits that are set first, in order, and then 0.
    private static readonly int[] KeptLanes = MakeKept(8, 1);

    // The same for 4 lanes of 8 bytes, each as its two halves of 4 bytes.
    private static readonly int[] KeptWideLanes = MakeKept(4, 2);

    private static int[] MakeKept(int lanes, int parts)
    {
        var table = new int[(1 << lanes) * 8];
        for (int bits = 0; bits < 1 << lanes; bits++)
        {
            int at = bits * 8;
            for (int lane = 0; lane < lanes; lane++)
                if ((bits >> lane & 1) != 0)
                    for (int part = 0; part < parts; part++) table[at++] = lane * parts + part;
        }
        return table;
    }

    /// <summary>
    /// The lanes of <paramref name="v"/> whose bit is set in
    /// <paramref name="bits"/>, next to each other from lane 0, in order. The
    /// lanes after them are unspecified.
    /// </summary>
    /// <remarks>
    /// <paramref name="bits"/> has no bit set beyond the number of lanes.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<T> KeptFirst<T>(Vector256<T> v, int bits)
    {
        ref int table = ref MemoryMarshal.GetArrayDataReference(
            Vector256<T>.Count == 4 ? KeptWideLanes : KeptLanes);
        var lanes = Vector256.LoadUnsafe(ref table, (nuint)(uint)bits * 8);
        return Vector256.ShuffleNative(v.AsInt32(), lanes).As<int, T>();
    }

    /// <summary>
    /// The numbers <c>start + i</c> of the bits <c>i</c> that are set in
    /// <paramref name="bits"/>, at most 8 of them, in order from lane 0. The
    /// lanes after them are unspecified.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> KeptNumbers(int start, int bits) =>
        Vector256.Create(start) +
        Vector256.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(KeptLanes), (nuint)(uint)bits * 8);

    // A vector loop over a `Vec` goes block by block: the whole vectors of the
    // block, then the elements that are left of it as the last lanes of one
    // more vector, under a mask. Everything is inlined, with no call: a call
    // would put the sums in memory.

    /// <summary>
    /// The elements from the cursor to the end of its leaf. Empty only when the
    /// walk is done.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<T> Block<T>(global::BjolangRuntime.VecCursor<T> cursor) => cursor.Block;

    /// <summary>
    /// Whether the walk has a whole vector ahead, or more than one leaf. For
    /// a vec of a few elements the scalar loop is faster: setting up the
    /// vectors took 5 to 9 ns.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool HasVectors<T>(global::BjolangRuntime.VecCursor<T> cursor) =>
        cursor.Block.Length >= Vector256<T>.Count || cursor.HasMoreBlocks;

    /// <summary>The cursor on the first element after <see cref="Block"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static global::BjolangRuntime.VecCursor<T> NextBlock<T>(global::BjolangRuntime.VecCursor<T> cursor) =>
        cursor.NextBlock();

    /// <summary>
    /// The last <paramref name="count"/> elements of <paramref name="block"/>
    /// in the last lanes. The other lanes are unspecified.
    /// </summary>
    /// <remarks>
    /// <paramref name="count"/> is less than a vector's, and it is all of the
    /// block when the block is shorter than a vector.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<T> Last<T>(ReadOnlySpan<T> block, int count)
    {
        ref T start = ref MemoryMarshal.GetReference(block);
        if (block.Length >= Vector256<T>.Count)
            return Vector256.LoadUnsafe(ref start, (nuint)(block.Length - Vector256<T>.Count));
        Vector256<T> lanes = default;
        ref T to = ref Unsafe.Add(ref Unsafe.As<Vector256<T>, T>(ref lanes), Vector256<T>.Count - count);
        for (int i = 0; i < count; i++) Unsafe.Add(ref to, i) = Unsafe.Add(ref start, i);
        return lanes;
    }

    /// <summary>The bits of the last <paramref name="count"/> lanes, as
    /// <see cref="Lanes"/> takes them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int LastBits<T>(int count)
    {
        int lanes = Vector256<T>.Count;
        return ((1 << count) - 1) << (lanes - count);
    }
}
