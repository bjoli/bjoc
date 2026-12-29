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

using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Text.Unicode;

namespace BjoString;

/// <summary>
/// The algorithms behind <see cref="Utf8String"/>, on spans of valid UTF-8.
/// Searching, comparing and copying go to .NET's vectorized span routines;
/// only what has no such routine (counting scalars, decoding at a boundary,
/// case and trim) is here.
/// </summary>
[NonUserCode]
internal static class Utf8Ops
{
    /// <summary>
    /// Allocates a byte array that the caller will immediately overwrite completely.
    /// Uses <c>new byte[]</c> below 2 KB to avoid the wrapper check in <see cref="GC.AllocateUninitializedArray{T}"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte[] AllocBytes(int length) =>
        length < 2048 ? new byte[length] : AllocLarge(length);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] AllocLarge(int length) => GC.AllocateUninitializedArray<byte>(length);

    /// <summary>Grows a stack/pooled index buffer by renting a doubled array from <see cref="ArrayPool{T}"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Span<int> GrowInts(Span<int> current, ref int[]? rented)
    {
        var next = ArrayPool<int>.Shared.Rent(current.Length * 2);
        current.CopyTo(next);
        if (rented is not null) ArrayPool<int>.Shared.Return(rented);
        rented = next;
        return next;
    }

    /// <summary>The width of the sequence a lead byte starts.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Width(byte lead) =>
        lead < 0x80 ? 1 : BitOperations.LeadingZeroCount((uint)(byte)~lead) - 24;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsContinuation(byte b) => (b & 0xC0) == 0x80;

    /// <summary>
    /// Decodes the scalar at a boundary of valid UTF-8. No checks beyond the
    /// span's own, because validity was proven when the string was made.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Rune Decode(ReadOnlySpan<byte> s, int i, out int width)
    {
        uint b0 = s[i];
        if (b0 < 0x80)
        {
            width = 1;
            return Unsafe.BitCast<uint, Rune>(b0);
        }
        ref byte p = ref Unsafe.Add(ref MemoryMarshal.GetReference(s), (nint)(uint)i);
        if (b0 < 0xE0)
        {
            width = 2;
            return Unsafe.BitCast<uint, Rune>(((b0 & 0x1F) << 6) | (Unsafe.Add(ref p, 1) & 0x3Fu));
        }
        if (b0 < 0xF0)
        {
            width = 3;
            return Unsafe.BitCast<uint, Rune>(((b0 & 0x0F) << 12) | ((Unsafe.Add(ref p, 1) & 0x3Fu) << 6) | (Unsafe.Add(ref p, 2) & 0x3Fu));
        }
        width = 4;
        return Unsafe.BitCast<uint, Rune>(((b0 & 0x07) << 18) | ((Unsafe.Add(ref p, 1) & 0x3Fu) << 12) | ((Unsafe.Add(ref p, 2) & 0x3Fu) << 6) | (Unsafe.Add(ref p, 3) & 0x3Fu));
    }

    /// <summary>
    /// Decodes a sequence of two to four bytes. The pair comes back in one
    /// register; an <c>out</c> width would keep a caller's loop state on the stack.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (Rune Rune, int Width) DecodeMulti(ReadOnlySpan<byte> s, int i)
    {
        uint b0 = s[i];
        int width = Width((byte)b0);
        // One check for the whole sequence, so the reads below need none; a
        // valid string at a boundary never fails it.
        if ((uint)(width - 2) > 2 || (uint)(i + width) > (uint)s.Length)
        {
            ThrowInvalid();
        }
        ref byte p = ref Unsafe.Add(ref MemoryMarshal.GetReference(s), (nint)(uint)i);
        uint b1 = Unsafe.Add(ref p, 1) & 0x3Fu;
        if (width == 2)
        {
            return (Unsafe.BitCast<uint, Rune>(((b0 & 0x1F) << 6) | b1), 2);
        }
        uint b2 = Unsafe.Add(ref p, 2) & 0x3Fu;
        if (width == 3)
        {
            return (Unsafe.BitCast<uint, Rune>(((b0 & 0x0F) << 12) | (b1 << 6) | b2), 3);
        }
        uint b3 = Unsafe.Add(ref p, 3) & 0x3Fu;
        return (Unsafe.BitCast<uint, Rune>(((b0 & 0x07) << 18) | (b1 << 12) | (b2 << 6) | b3), 4);
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowInvalid() =>
        throw new InvalidOperationException("Decoding UTF-8 off a scalar boundary or past the end.");

    /// <summary>The start of the scalar that ends at <paramref name="end"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int StartOfLast(ReadOnlySpan<byte> s, int end)
    {
        int i = end - 1;
        while (IsContinuation(s[i]))
        {
            i--;
        }
        return i;
    }

    /// <summary>The number of scalars: the bytes that are not continuation bytes.</summary>
    public static int CountScalars(ReadOnlySpan<byte> s)
    {
        ref byte r = ref MemoryMarshal.GetReference(s);
        int n = 0;
        int i = 0;
        // Continuation bytes are 0x80..0xBF, which as signed bytes is everything up to -65.
        if (Vector256.IsHardwareAccelerated && s.Length >= Vector256<byte>.Count)
        {
            var limit = Vector256.Create((sbyte)-65);
            for (; i <= s.Length - Vector256<byte>.Count; i += Vector256<byte>.Count)
            {
                var v = Vector256.LoadUnsafe(ref r, (nuint)i).AsSByte();
                n += BitOperations.PopCount(Vector256.GreaterThan(v, limit).ExtractMostSignificantBits());
            }
        }
        else if (Vector128.IsHardwareAccelerated && s.Length >= Vector128<byte>.Count)
        {
            var limit = Vector128.Create((sbyte)-65);
            for (; i <= s.Length - Vector128<byte>.Count; i += Vector128<byte>.Count)
            {
                var v = Vector128.LoadUnsafe(ref r, (nuint)i).AsSByte();
                n += BitOperations.PopCount(Vector128.GreaterThan(v, limit).ExtractMostSignificantBits());
            }
        }
        for (; i < s.Length; i++)
        {
            if ((sbyte)Unsafe.Add(ref r, i) > -65)
            {
                n++;
            }
        }
        return n;
    }

    private static readonly ulong Seed = (ulong)Random.Shared.NextInt64() | 1UL;
    private const ulong P0 = 0xA0761D6478BD642FUL;
    private const ulong P1 = 0xE7037ED1A0B428DBUL;
    private const ulong P2 = 0x8EBC6AF09C88C6E3UL;
    private const ulong P3 = 0x589965CC75374CC3UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Mix(ulong a, ulong b)
    {
        ulong hi = Math.BigMul(a, b, out ulong lo);
        return hi ^ lo;
    }

    /// <summary>
    /// A per-process randomized Wyhash-style folded-multiply hash of the bytes,
    /// inlined for short strings (up to 16 bytes) and 4-way unrolled for long ones.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Hash(ReadOnlySpan<byte> s)
    {
        ref byte r = ref MemoryMarshal.GetReference(s);
        int len = s.Length;
        ulong seed = Seed ^ (uint)len;
        if (len <= 16)
        {
            ulong a, b;
            if (len >= 4)
            {
                if (len >= 8)
                {
                    a = Unsafe.ReadUnaligned<ulong>(ref r);
                    b = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, len - 8));
                }
                else
                {
                    a = Unsafe.ReadUnaligned<uint>(ref r);
                    b = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref r, len - 4));
                }
            }
            else if (len > 0)
            {
                a = ((ulong)r << 16) | ((ulong)Unsafe.Add(ref r, len >> 1) << 8) | Unsafe.Add(ref r, len - 1);
                b = 0;
            }
            else
            {
                a = 0;
                b = 0;
            }
            ulong h = Mix(a ^ P0, b ^ seed);
            return (int)(h ^ (h >> 32));
        }
        return HashLong(ref r, len, seed);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int HashLong(ref byte r, int len, ulong seed)
    {
        nuint i = 0;
        nuint remaining = (nuint)len;
        if (remaining > 64)
        {
            ulong s0 = seed;
            ulong s1 = seed ^ P1;
            ulong s2 = seed ^ P2;
            ulong s3 = seed ^ P3;
            do
            {
                s0 = Mix(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, i)) ^ P0,
                         Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, i + 8)) ^ s0);
                s1 = Mix(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, i + 16)) ^ P1,
                         Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, i + 24)) ^ s1);
                s2 = Mix(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, i + 32)) ^ P2,
                         Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, i + 40)) ^ s2);
                s3 = Mix(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, i + 48)) ^ P3,
                         Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, i + 56)) ^ s3);
                i += 64;
                remaining -= 64;
            } while (remaining > 64);
            seed = s0 ^ s1 ^ s2 ^ s3;
        }
        while (remaining > 16)
        {
            seed = Mix(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, i)) ^ P0,
                       Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, i + 8)) ^ seed);
            i += 16;
            remaining -= 16;
        }
        ulong a = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, (nuint)len - 16));
        ulong b = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, (nuint)len - 8));
        ulong h = Mix(a ^ P0, b ^ seed);
        return (int)(h ^ (h >> 32));
    }

    /// <summary>Byte order, which for UTF-8 is scalar order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Compare(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        // Most strings that differ do so in the first byte, which is cheaper
        // to check than to set up the vectorized compare.
        if (a.Length != 0 && b.Length != 0)
        {
            int d = MemoryMarshal.GetReference(a) - MemoryMarshal.GetReference(b);
            if (d != 0) return d;
        }
        return a.SequenceCompareTo(b);
    }

    /// <summary>The UTF-8 encoding of a scalar, for searching.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<byte> Encode(Rune r, Span<byte> buffer) => buffer[..r.EncodeToUtf8(buffer)];

    // A set to search for, made from a string of characters: the bytes as a
    // `SearchValues` when they are all ASCII, and null when they are not.
    [NonUserCode]
    private sealed class CharSet(SearchValues<byte>? ascii)
    {
        public readonly SearchValues<byte>? Ascii = ascii;
    }

    // The sets made, by the array of the string they were made from. A set is
    // usually a constant, so it is made once. The table holds the arrays
    // weakly, so a set made from a string that is gone is dropped.
    private static readonly ConditionalWeakTable<byte[], CharSet> CharSets = new();

    // The last set looked up on this thread. A loop that searches with one set
    // many times, an escaper's, then pays a reference comparison a search
    // rather than a lookup in the table.
    [ThreadStatic] private static byte[]? s_lastSetBytes;
    [ThreadStatic] private static CharSet? s_lastSet;

    private static CharSet MakeSet(ReadOnlySpan<byte> chars) =>
        new(Ascii.IsValid(chars) ? SearchValues.Create(chars) : null);

    // A method rather than a lambda, which would be a method of a class the
    // compiler makes, and that class would not be [NonUserCode].
    private static CharSet MakeSetOf(byte[] chars) => MakeSet(chars);

    private static readonly ConditionalWeakTable<byte[], CharSet>.CreateValueCallback MakeSetFor = MakeSetOf;

    /// <summary>
    /// Returns a cached ASCII <see cref="SearchValues{T}"/> for <paramref name="chars"/>,
    /// or null if any scalar in <paramref name="chars"/> is non-ASCII.
    /// </summary>
    public static SearchValues<byte>? AsciiSet(Utf8String chars)
    {
        var bytes = chars.Bytes;
        if (bytes is null)
        {
            return SearchValues.Create(ReadOnlySpan<byte>.Empty);
        }
        if (ReferenceEquals(bytes, s_lastSetBytes))
        {
            return s_lastSet!.Ascii;
        }
        var set = CharSets.GetValue(bytes, MakeSetFor);
        s_lastSetBytes = bytes;
        s_lastSet = set;
        return set.Ascii;
    }

    /// <summary>
    /// Returns the byte offset of the first scalar in <paramref name="s"/> that appears in
    /// <paramref name="chars"/>, or -1 if none matches (used when <paramref name="chars"/> is not all ASCII).
    /// </summary>
    public static int IndexOfAnyRune(ReadOnlySpan<byte> s, Utf8String chars) =>
        IndexOfAnyRune(s, chars.AsSpan());

    /// <summary>
    /// Returns the byte offset of the first scalar in <paramref name="s"/> that appears in
    /// <paramref name="needle"/>, or -1 if none matches.
    /// </summary>
    public static int IndexOfAnyRune(ReadOnlySpan<byte> s, ReadOnlySpan<byte> needle)
    {
        int at = 0;
        while (at < s.Length)
        {
            byte lead = s[at];
            int w = Width(lead);
            if (w == 1 ? needle.IndexOf(lead) >= 0 : needle.IndexOf(s.Slice(at, w)) >= 0)
            {
                return at;
            }
            at += w;
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOf(ReadOnlySpan<byte> s, Rune r)
    {
        if (r.Value < 0x80)
        {
            return s.IndexOf((byte)r.Value);
        }
        return s.IndexOf(Encode(r, stackalloc byte[4]));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int LastIndexOf(ReadOnlySpan<byte> s, Rune r)
    {
        if (r.Value < 0x80)
        {
            return s.LastIndexOf((byte)r.Value);
        }
        return s.LastIndexOf(Encode(r, stackalloc byte[4]));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiWhiteSpace(byte b) => b == (byte)' ' || (uint)(b - '\t') <= '\r' - '\t';

    /// <summary>The bytes left after trimming white space (as <see cref="Rune.IsWhiteSpace"/> says).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (int Start, int End) TrimBounds(ReadOnlySpan<byte> s, bool start, bool end)
    {
        int lo = 0;
        int hi = s.Length;
        if (hi == 0) return (0, 0);
        ref byte p = ref MemoryMarshal.GetReference(s);
        if (start)
        {
            while (lo < hi)
            {
                byte b = Unsafe.Add(ref p, (nint)(uint)lo);
                if (b < 0x80)
                {
                    if (!IsAsciiWhiteSpace(b)) break;
                    lo++;
                }
                else
                {
                    Rune r = Decode(s, lo, out int w);
                    if (!Rune.IsWhiteSpace(r)) break;
                    lo += w;
                }
            }
        }
        if (end)
        {
            while (hi > lo)
            {
                byte b = Unsafe.Add(ref p, (nint)(uint)(hi - 1));
                if (b < 0x80)
                {
                    if (!IsAsciiWhiteSpace(b)) break;
                    hi--;
                }
                else
                {
                    int at = StartOfLast(s, hi);
                    if (!Rune.IsWhiteSpace(Decode(s, at, out _))) break;
                    hi = at;
                }
            }
        }
        return (lo, hi);
    }

    /// <summary>
    /// Upper- or lowercases every scalar in the invariant culture; returns null when
    /// nothing changes so the caller can reuse the original string.
    /// <summary>
    /// Case-maps <paramref name="s"/> in the invariant culture.
    /// Returns <see langword="null"/> when no scalar changes (zero allocation).
    /// </summary>
    public static byte[]? MapCase(ReadOnlySpan<byte> s, bool upper)
    {
        int len = s.Length;
        int firstNonAscii = s.IndexOfAnyExceptInRange((byte)0, (byte)0x7F);
        byte lo = upper ? (byte)'a' : (byte)'A';
        if (firstNonAscii < 0)
        {
            if (s.IndexOfAnyInRange(lo, (byte)(lo + 25)) < 0) return null;
            var all = AllocBytes(len);
            MapAscii(s, all, upper);
            return all;
        }

        // Phase 1: find the first scalar whose case changes without allocating.
        ref byte src = ref MemoryMarshal.GetReference(s);
        int i = 0;
        if (firstNonAscii > 0)
        {
            int hit = s[..firstNonAscii].IndexOfAnyInRange(lo, (byte)(lo + 25));
            if (hit >= 0)
            {
                return MapCaseFrom(s, hit, upper, lo);
            }
            i = firstNonAscii;
        }

        while (i < len)
        {
            byte b0 = Unsafe.Add(ref src, (nint)(uint)i);
            if (b0 < 0x80)
            {
                if ((uint)(b0 - lo) <= 25u) return MapCaseFrom(s, i, upper, lo);
                i++;
                if (i < len && Unsafe.Add(ref src, (nint)(uint)i) < 0x80)
                {
                    int run = s[i..].IndexOfAnyExceptInRange((byte)0, (byte)0x7F);
                    if (run < 0) run = len - i;
                    int hit = s.Slice(i, run).IndexOfAnyInRange(lo, (byte)(lo + 25));
                    if (hit >= 0) return MapCaseFrom(s, i + hit, upper, lo);
                    i += run;
                }
            }
            else
            {
                Rune r = DecodeNonAscii(ref src, i, out int w);
                Rune mapped = upper ? Rune.ToUpperInvariant(r) : Rune.ToLowerInvariant(r);
                if (mapped != r) return MapCaseFrom(s, i, upper, lo);
                i += w;
            }
        }
        return null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] MapCaseFrom(ReadOnlySpan<byte> s, int firstChange, bool upper, byte lo)
    {
        int len = s.Length;
        byte[] dst = AllocBytes(len);
        if (firstChange > 0)
        {
            s[..firstChange].CopyTo(dst);
        }

        ref byte src = ref MemoryMarshal.GetReference(s);
        ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(dst);
        int i = firstChange;
        int outPos = firstChange;

        while (i < len)
        {
            byte b0 = Unsafe.Add(ref src, (nint)(uint)i);
            if (b0 < 0x80)
            {
                if (outPos >= dst.Length)
                {
                    dst = GrowCaseBuffer(dst, outPos, len - i);
                    dstRef = ref MemoryMarshal.GetArrayDataReference(dst);
                }
                Unsafe.Add(ref dstRef, (nint)(uint)outPos++) = (uint)(b0 - lo) <= 25u ? (byte)(b0 ^ 0x20) : b0;
                i++;

                // Bulk-map long ASCII runs; keep short ASCII runs (spaces, punctuation) inline.
                if (i + 15 < len && Unsafe.Add(ref src, (nint)(uint)i) < 0x80 && Unsafe.Add(ref src, (nint)(uint)(i + 1)) < 0x80)
                {
                    int run = s[i..].IndexOfAnyExceptInRange((byte)0, (byte)0x7F);
                    if (run < 0) run = len - i;
                    if (run >= 16)
                    {
                        if (outPos + run > dst.Length)
                        {
                            dst = GrowCaseBuffer(dst, outPos, run);
                            dstRef = ref MemoryMarshal.GetArrayDataReference(dst);
                        }
                        MapAscii(s.Slice(i, run), dst.AsSpan(outPos, run), upper);
                        outPos += run;
                        i += run;
                    }
                }
            }
            else
            {
                Rune r = DecodeNonAscii(ref src, i, out int w);
                Rune mapped = upper ? Rune.ToUpperInvariant(r) : Rune.ToLowerInvariant(r);
                if (mapped == r)
                {
                    if (outPos + w > dst.Length)
                    {
                        dst = GrowCaseBuffer(dst, outPos, len - i);
                        dstRef = ref MemoryMarshal.GetArrayDataReference(dst);
                    }
                    ref byte sp = ref Unsafe.Add(ref src, (nint)(uint)i);
                    ref byte dp = ref Unsafe.Add(ref dstRef, (nint)(uint)outPos);
                    dp = sp;
                    Unsafe.Add(ref dp, 1) = Unsafe.Add(ref sp, 1);
                    if (w >= 3)
                    {
                        Unsafe.Add(ref dp, 2) = Unsafe.Add(ref sp, 2);
                        if (w == 4) Unsafe.Add(ref dp, 3) = Unsafe.Add(ref sp, 3);
                    }
                    outPos += w;
                }
                else
                {
                    uint v = (uint)mapped.Value;
                    int mw = v < 0x80 ? 1 : v < 0x800 ? 2 : v < 0x10000 ? 3 : 4;
                    if (outPos + mw > dst.Length)
                    {
                        dst = GrowCaseBuffer(dst, outPos, Math.Max(mw, len - i));
                        dstRef = ref MemoryMarshal.GetArrayDataReference(dst);
                    }
                    ref byte dp = ref Unsafe.Add(ref dstRef, (nint)(uint)outPos);
                    if (mw == 1)
                    {
                        dp = (byte)v;
                    }
                    else if (mw == 2)
                    {
                        dp = (byte)(0xC0 | (v >> 6));
                        Unsafe.Add(ref dp, 1) = (byte)(0x80 | (v & 0x3F));
                    }
                    else if (mw == 3)
                    {
                        dp = (byte)(0xE0 | (v >> 12));
                        Unsafe.Add(ref dp, 1) = (byte)(0x80 | ((v >> 6) & 0x3F));
                        Unsafe.Add(ref dp, 2) = (byte)(0x80 | (v & 0x3F));
                    }
                    else
                    {
                        dp = (byte)(0xF0 | (v >> 18));
                        Unsafe.Add(ref dp, 1) = (byte)(0x80 | ((v >> 12) & 0x3F));
                        Unsafe.Add(ref dp, 2) = (byte)(0x80 | ((v >> 6) & 0x3F));
                        Unsafe.Add(ref dp, 3) = (byte)(0x80 | (v & 0x3F));
                    }
                    outPos += mw;
                }
                i += w;
            }
        }

        if (outPos == dst.Length) return dst;
        var exact = AllocBytes(outPos);
        dst.AsSpan(0, outPos).CopyTo(exact);
        return exact;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] GrowCaseBuffer(byte[] current, int used, int remaining)
    {
        int nextLen = checked(Math.Max(current.Length + 64, used + remaining + 32));
        var bigger = AllocBytes(nextLen);
        current.AsSpan(0, used).CopyTo(bigger);
        return bigger;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Rune DecodeNonAscii(ref byte src, int i, out int width)
    {
        ref byte p = ref Unsafe.Add(ref src, (nint)(uint)i);
        uint b0 = p;
        if (b0 < 0xE0)
        {
            width = 2;
            return Unsafe.BitCast<uint, Rune>(((b0 & 0x1Fu) << 6) | (Unsafe.Add(ref p, 1) & 0x3Fu));
        }
        if (b0 < 0xF0)
        {
            width = 3;
            return Unsafe.BitCast<uint, Rune>(((b0 & 0x0Fu) << 12) | ((Unsafe.Add(ref p, 1) & 0x3Fu) << 6) | (Unsafe.Add(ref p, 2) & 0x3Fu));
        }
        width = 4;
        return Unsafe.BitCast<uint, Rune>(((b0 & 0x07u) << 18) | ((Unsafe.Add(ref p, 1) & 0x3Fu) << 12) | ((Unsafe.Add(ref p, 2) & 0x3Fu) << 6) | (Unsafe.Add(ref p, 3) & 0x3Fu));
    }

    private static void MapAscii(ReadOnlySpan<byte> src, Span<byte> dst, bool upper)
    {
        if (upper)
        {
            Ascii.ToUpper(src, dst, out _);
        }
        else
        {
            Ascii.ToLower(src, dst, out _);
        }
    }

    /// <summary>Reverses the scalars of <paramref name="s"/>; the byte length does not change.</summary>
    public static byte[] Reverse(ReadOnlySpan<byte> s)
    {
        int len = s.Length;
        var r = AllocBytes(len);
        var d = r.AsSpan();
        s.CopyTo(d);
        d.Reverse();

        // Reversing all bytes reverses multi-byte UTF-8 sequences too, placing
        // continuation bytes before their lead byte. Restore each sequence.
        ref byte p = ref MemoryMarshal.GetArrayDataReference(r);
        int i = 0;
        while (i < len)
        {
            byte b0 = Unsafe.Add(ref p, (nint)(uint)i);
            if (b0 < 0x80)
            {
                i++;
                if (i < len && Unsafe.Add(ref p, (nint)(uint)i) < 0x80)
                {
                    int skip = d[i..].IndexOfAnyExceptInRange((byte)0, (byte)0x7F);
                    if (skip < 0) break;
                    i += skip;
                }
                else
                {
                    continue;
                }
                b0 = Unsafe.Add(ref p, (nint)(uint)i);
            }

            // SWAR fast path for 4 consecutive reversed 2-byte UTF-8 scalars (8 bytes):
            // even bytes are continuations (& 0xC0 == 0x80), odd bytes are 2-byte leads (& 0xE0 == 0xC0).
            if (BitConverter.IsLittleEndian)
            {
                while (i + 8 <= len)
                {
                    ulong w = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, (nint)(uint)i));
                    if ((w & 0xE0C0_E0C0_E0C0_E0C0UL) != 0xC080_C080_C080_C080UL) break;
                    ulong swapped = ((w & 0x00FF_00FF_00FF_00FFUL) << 8) | ((w >> 8) & 0x00FF_00FF_00FF_00FFUL);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref p, (nint)(uint)i), swapped);
                    i += 8;
                }
            }
            if (i >= len) break;
            b0 = Unsafe.Add(ref p, (nint)(uint)i);
            if (b0 < 0x80) continue;

            byte b1 = Unsafe.Add(ref p, (nint)(uint)(i + 1));
            if ((b1 & 0xC0) != 0x80)
            {
                Unsafe.Add(ref p, (nint)(uint)i) = b1;
                Unsafe.Add(ref p, (nint)(uint)(i + 1)) = b0;
                i += 2;
            }
            else
            {
                byte b2 = Unsafe.Add(ref p, (nint)(uint)(i + 2));
                if ((b2 & 0xC0) != 0x80)
                {
                    Unsafe.Add(ref p, (nint)(uint)i) = b2;
                    Unsafe.Add(ref p, (nint)(uint)(i + 2)) = b0;
                    i += 3;
                }
                else
                {
                    byte b3 = Unsafe.Add(ref p, (nint)(uint)(i + 3));
                    Unsafe.Add(ref p, (nint)(uint)i) = b3;
                    Unsafe.Add(ref p, (nint)(uint)(i + 1)) = b2;
                    Unsafe.Add(ref p, (nint)(uint)(i + 2)) = b1;
                    Unsafe.Add(ref p, (nint)(uint)(i + 3)) = b0;
                    i += 4;
                }
            }
        }
        return r;
    }

    /// <summary>
    /// Replaces every non-overlapping occurrence of <paramref name="old"/> (non-empty) in a single scan;
    /// returns null when no occurrence is found.
    /// </summary>
    public static byte[]? Replace(ReadOnlySpan<byte> s, ReadOnlySpan<byte> old, ReadOnlySpan<byte> replacement)
    {
        int first = old.Length == 1 ? s.IndexOf(old[0]) : s.IndexOf(old);
        if (first < 0) return null;

        // 1-byte -> 1-byte replacement uses SIMD Span<byte>.Replace.
        if (old.Length == 1 && replacement.Length == 1)
        {
            var r = AllocBytes(s.Length);
            s.CopyTo(r);
            r.AsSpan(first).Replace(old[0], replacement[0]);
            return r;
        }

        // Same-length replacement has known output size, so copy in one pass.
        if (old.Length == replacement.Length)
        {
            var r = AllocBytes(s.Length);
            ref byte srcRef = ref MemoryMarshal.GetReference(s);
            ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(r);
            ref byte repRef = ref MemoryMarshal.GetReference(replacement);
            int repLen = replacement.Length;
            int src = 0;
            int match = first;
            while (true)
            {
                int chunk = match - src;
                if (chunk > 0)
                {
                    Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dstRef, src), ref Unsafe.Add(ref srcRef, src), (uint)chunk);
                }
                Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dstRef, match), ref repRef, (uint)repLen);
                src = match + repLen;
                int k = s[src..].IndexOf(old);
                if (k < 0) break;
                match = src + k;
            }
            int tail = s.Length - src;
            if (tail > 0)
            {
                Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dstRef, src), ref Unsafe.Add(ref srcRef, src), (uint)tail);
            }
            return r;
        }

        // General case: record match offsets in one pass, then allocate exact output once.
        Span<int> stackIdx = stackalloc int[128];
        int[]? rented = null;
        Span<int> matches = stackIdx;
        int count = 0;
        matches[count++] = first;
        int pos = first + old.Length;
        while (true)
        {
            int k = old.Length == 1 ? s[pos..].IndexOf(old[0]) : s[pos..].IndexOf(old);
            if (k < 0) break;
            if (count == matches.Length) matches = GrowInts(matches, ref rented);
            int m = pos + k;
            matches[count++] = m;
            pos = m + old.Length;
        }

        try
        {
            int outLen = checked(s.Length + count * (replacement.Length - old.Length));
            var r = AllocBytes(outLen);
            ref byte srcRef = ref MemoryMarshal.GetReference(s);
            ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(r);
            ref byte repRef = ref MemoryMarshal.GetReference(replacement);
            int src = 0, dst = 0;
            for (int i = 0; i < count; i++)
            {
                int m = matches[i];
                int chunk = m - src;
                if (chunk > 0)
                {
                    Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dstRef, dst), ref Unsafe.Add(ref srcRef, src), (uint)chunk);
                    dst += chunk;
                }
                if (replacement.Length > 0)
                {
                    Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dstRef, dst), ref repRef, (uint)replacement.Length);
                    dst += replacement.Length;
                }
                src = m + old.Length;
            }
            int tail = s.Length - src;
            if (tail > 0)
            {
                Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dstRef, dst), ref Unsafe.Add(ref srcRef, src), (uint)tail);
            }
            return r;
        }
        finally
        {
            if (rented is not null) ArrayPool<int>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// The scalars of a .NET string as UTF-8. An unpaired surrogate becomes
    /// U+FFFD, as <see cref="Rune.DecodeFromUtf16"/> reads it.
    /// </summary>
    public static byte[] FromUtf16(ReadOnlySpan<char> s)
    {
        if (s.IsEmpty) return [];
        int byteCount = Encoding.UTF8.GetByteCount(s);
        var r = AllocBytes(byteCount);
        Encoding.UTF8.GetBytes(s, r);
        return r;
    }

    /// <summary>Invalid sequences replaced with U+FFFD, as <see cref="Encoding.UTF8"/> decodes them.</summary>
    public static byte[] Lossy(ReadOnlySpan<byte> s) =>
        Utf8.IsValid(s) ? s.ToArray() : Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(s));
}

/// <summary>
/// A growable byte buffer that starts on the stack and moves to the array pool
/// past that, for results whose length is not known in advance.
/// </summary>
[NonUserCode]
internal ref struct ByteBuffer
{
    private byte[]? _rented;
    private Span<byte> _span;
    private int _length;

    public ByteBuffer(Span<byte> initial)
    {
        _span = initial;
        _length = 0;
        _rented = null;
    }

    public readonly int Length => _length;

    public readonly ReadOnlySpan<byte> Written => _span[.._length];

    /// <summary>Room for <paramref name="n"/> more bytes; commit them with <see cref="Advance"/>.</summary>
    public Span<byte> Reserve(int n)
    {
        if (_span.Length - _length < n)
        {
            Grow(n);
        }
        return _span.Slice(_length, n);
    }

    public void Advance(int n) => _length += n;

    public void Append(ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(Reserve(bytes.Length));
        _length += bytes.Length;
    }

    public void Append(Rune r)
    {
        if (r.Value < 0x80)
        {
            Reserve(1)[0] = (byte)r.Value;
            _length++;
            return;
        }
        _length += r.EncodeToUtf8(Reserve(4));
    }

    private void Grow(int n)
    {
        var bigger = ArrayPool<byte>.Shared.Rent(Math.Max(_span.Length * 2, checked(_length + n)));
        _span[.._length].CopyTo(bigger);
        if (_rented is not null)
        {
            ArrayPool<byte>.Shared.Return(_rented);
        }
        _rented = bigger;
        _span = bigger;
    }

    public readonly byte[] ToArray()
    {
        var r = Utf8Ops.AllocBytes(_length);
        _span[.._length].CopyTo(r);
        return r;
    }

    public void Dispose()
    {
        if (_rented is not null)
        {
            ArrayPool<byte>.Shared.Return(_rented);
            _rented = null;
        }
    }
}
