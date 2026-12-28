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

namespace BjoString;

// Search and transformation operations on Utf8String.
// Modifying operations return `this` when nothing changes.
[NonUserCode]
public readonly partial struct Utf8String
{
    public bool Contains(Utf8String needle) => AsSpan().IndexOf(needle.AsSpan()) >= 0;

    public bool Contains(Rune r) => Utf8Ops.IndexOf(AsSpan(), r) >= 0;

    public bool StartsWith(Utf8String prefix) => AsSpan().StartsWith(prefix.AsSpan());

    public bool EndsWith(Utf8String suffix) => AsSpan().EndsWith(suffix.AsSpan());

    /// <summary>Returns the cursor of the first occurrence of <paramref name="needle"/>, or null.</summary>
    public StringCursor? IndexOf(Utf8String needle)
    {
        int i = AsSpan().IndexOf(needle.AsSpan());
        return i < 0 ? null : new StringCursor(i);
    }

    /// <summary>Returns the cursor of the first occurrence at or after <paramref name="from"/>, or null.</summary>
    public StringCursor? IndexOf(Utf8String needle, StringCursor from)
    {
        int len = ByteLength;
        if ((uint)from.Offset > (uint)len)
        {
            throw new ArgumentOutOfRangeException(nameof(from), "The cursor is outside the string.");
        }
        int i = new ReadOnlySpan<byte>(_bytes, from.Offset, len - from.Offset).IndexOf(needle.AsSpan());
        return i < 0 ? null : new StringCursor(from.Offset + i);
    }

    public StringCursor? IndexOf(Rune r)
    {
        int i = Utf8Ops.IndexOf(AsSpan(), r);
        return i < 0 ? null : new StringCursor(i);
    }

    /// <summary>
    /// Returns the cursor of the first scalar at or after <paramref name="from"/>
    /// that appears in <paramref name="chars"/>, or null.
    /// </summary>
    public StringCursor? IndexOfAny(Utf8String chars, StringCursor from)
    {
        int len = ByteLength;
        if ((uint)from.Offset > (uint)len)
        {
            throw new ArgumentOutOfRangeException(nameof(from), "The cursor is outside the string.");
        }
        var rest = new ReadOnlySpan<byte>(_bytes, from.Offset, len - from.Offset);
        int i = Utf8Ops.AsciiSet(chars) is { } set
            ? rest.IndexOfAny(set)
            : Utf8Ops.IndexOfAnyRune(rest, chars);
        return i < 0 ? null : new StringCursor(from.Offset + i);
    }

    /// <summary>Returns the cursor of the last occurrence of <paramref name="needle"/>, or null.</summary>
    public StringCursor? LastIndexOf(Utf8String needle)
    {
        int i = AsSpan().LastIndexOf(needle.AsSpan());
        return i < 0 ? null : new StringCursor(i);
    }

    public StringCursor? LastIndexOf(Rune r)
    {
        int i = Utf8Ops.LastIndexOf(AsSpan(), r);
        return i < 0 ? null : new StringCursor(i);
    }

    /// <summary>
    /// Copies bytes <c>[start, start + length)</c> into a new string after verifying range
    /// and UTF-8 scalar boundaries. Returns <c>this</c> when selecting the entire string.
    /// </summary>
    public Utf8String SubstringBytes(int start, int length)
    {
        var span = AsSpan();
        if ((uint)start > (uint)span.Length || (uint)length > (uint)(span.Length - start))
        {
            throw new ArgumentOutOfRangeException(nameof(start), "substring: the bytes are outside the string.");
        }
        if (!Cursors.IsBoundary(span, start) || !Cursors.IsBoundary(span, start + length))
        {
            throw new ArgumentException("substring: a byte offset is in the middle of a character.", nameof(start));
        }
        return CopyOf(start, start + length);
    }

    /// <summary>Returns the text between two cursors (second exclusive), or <c>this</c> if selecting the whole string.</summary>
    public Utf8String Substring(StringCursor start, StringCursor end)
    {
        CheckSpan(start, end, "substring");
        return CopyOf(start.Offset, end.Offset);
    }

    /// <summary>Returns a copy of <c>[lo, hi)</c>, or <c>this</c> when selecting the entire string.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Utf8String CopyOf(int lo, int hi)
    {
        if (_bytes is null) return default;
        if (lo == 0 && hi == _bytes.Length) return this;
        int len = hi - lo;
        if (len == 0) return default;
        var r = Utf8Ops.AllocBytes(len);
        Unsafe.CopyBlockUnaligned(
            ref MemoryMarshal.GetArrayDataReference(r),
            ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_bytes), (nint)(uint)lo),
            (uint)len);
        return new(r);
    }

    public static Utf8String Concat(Utf8String a, Utf8String b)
    {
        byte[]? ba = a._bytes, bb = b._bytes;
        if (ba is null) return b;
        if (bb is null) return a;
        int la = ba.Length, lb = bb.Length;
        var r = Utf8Ops.AllocBytes(checked(la + lb));
        ref byte dst = ref MemoryMarshal.GetArrayDataReference(r);
        Unsafe.CopyBlockUnaligned(ref dst, ref MemoryMarshal.GetArrayDataReference(ba), (uint)la);
        Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dst, (nint)(uint)la), ref MemoryMarshal.GetArrayDataReference(bb), (uint)lb);
        return new(r);
    }

    public static Utf8String Concat(Utf8String a, Utf8String b, Utf8String c)
    {
        byte[]? ba = a._bytes, bb = b._bytes, bc = c._bytes;
        if (ba is null) return Concat(b, c);
        if (bb is null) return Concat(a, c);
        if (bc is null) return Concat(a, b);
        int la = ba.Length, lb = bb.Length, lc = bc.Length;
        var r = Utf8Ops.AllocBytes(checked(la + lb + lc));
        ref byte dst = ref MemoryMarshal.GetArrayDataReference(r);
        Unsafe.CopyBlockUnaligned(ref dst, ref MemoryMarshal.GetArrayDataReference(ba), (uint)la);
        Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dst, (nint)(uint)la), ref MemoryMarshal.GetArrayDataReference(bb), (uint)lb);
        Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dst, (nint)(uint)(la + lb)), ref MemoryMarshal.GetArrayDataReference(bc), (uint)lc);
        return new(r);
    }

    public static Utf8String Concat(Utf8String a, Utf8String b, Utf8String c, Utf8String d)
    {
        byte[]? ba = a._bytes, bb = b._bytes, bc = c._bytes, bd = d._bytes;
        if (ba is null) return Concat(b, c, d);
        if (bb is null) return Concat(a, c, d);
        if (bc is null) return Concat(a, b, d);
        if (bd is null) return Concat(a, b, c);
        int la = ba.Length, lb = bb.Length, lc = bc.Length, ld = bd.Length;
        var r = Utf8Ops.AllocBytes(checked(la + lb + lc + ld));
        ref byte dst = ref MemoryMarshal.GetArrayDataReference(r);
        Unsafe.CopyBlockUnaligned(ref dst, ref MemoryMarshal.GetArrayDataReference(ba), (uint)la);
        Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dst, (nint)(uint)la), ref MemoryMarshal.GetArrayDataReference(bb), (uint)lb);
        Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dst, (nint)(uint)(la + lb)), ref MemoryMarshal.GetArrayDataReference(bc), (uint)lc);
        Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dst, (nint)(uint)(la + lb + lc)), ref MemoryMarshal.GetArrayDataReference(bd), (uint)ld);
        return new(r);
    }

    /// <summary>Concatenates all parts in a single exact-sized allocation.</summary>
    public static Utf8String Concat(params ReadOnlySpan<Utf8String> parts)
    {
        int length = 0;
        int nonEmpty = 0;
        Utf8String last = default;
        foreach (var p in parts)
        {
            if (p._bytes is { } b)
            {
                length = checked(length + b.Length);
                nonEmpty++;
                last = p;
            }
        }
        if (nonEmpty == 0) return default;
        if (nonEmpty == 1) return last;
        var r = Utf8Ops.AllocBytes(length);
        ref byte dst = ref MemoryMarshal.GetArrayDataReference(r);
        int at = 0;
        foreach (var p in parts)
        {
            if (p._bytes is { } b)
            {
                Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dst, (nint)(uint)at), ref MemoryMarshal.GetArrayDataReference(b), (uint)b.Length);
                at += b.Length;
            }
        }
        return new(r);
    }

    public static Utf8String Join(Utf8String separator, IEnumerable<Utf8String> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        return Join(separator, parts is Utf8String[] array ? array : parts.ToArray());
    }

    public static Utf8String Join(Utf8String separator, ReadOnlySpan<Utf8String> parts)
    {
        if (parts.Length == 0) return default;
        if (parts.Length == 1) return parts[0];
        byte[]? sep = separator._bytes;
        int sepLen = sep?.Length ?? 0;
        int length = checked(sepLen * (parts.Length - 1));
        foreach (var p in parts)
        {
            if (p._bytes is { } b) length = checked(length + b.Length);
        }
        if (length == 0) return default;
        var r = Utf8Ops.AllocBytes(length);
        ref byte dst = ref MemoryMarshal.GetArrayDataReference(r);
        int at = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0 && sep is not null)
            {
                Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dst, (nint)(uint)at), ref MemoryMarshal.GetArrayDataReference(sep), (uint)sepLen);
                at += sepLen;
            }
            if (parts[i]._bytes is { } b)
            {
                Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dst, (nint)(uint)at), ref MemoryMarshal.GetArrayDataReference(b), (uint)b.Length);
                at += b.Length;
            }
        }
        return new(r);
    }

    /// <summary>
    /// Replaces every non-overlapping occurrence of <paramref name="old"/>, left to right;
    /// returns <c>this</c> when none is found.
    /// </summary>
    public Utf8String Replace(Utf8String old, Utf8String replacement)
    {
        if (old.IsEmpty)
        {
            throw new ArgumentException("string-replace: the string to replace is empty.", nameof(old));
        }
        var r = Utf8Ops.Replace(AsSpan(), old.AsSpan(), replacement.AsSpan());
        return r is null ? this : new(r);
    }

    /// <summary>
    /// Splits at the first occurrence of <paramref name="separator"/>, returning the parts before and after it,
    /// or <see langword="false"/> if the separator is not found.
    /// </summary>
    public bool TrySplitOnce(Utf8String separator, out Utf8String before, out Utf8String after)
    {
        var text = AsSpan();
        var sep = separator.AsSpan();
        int k = sep.Length == 1 ? text.IndexOf(sep[0]) : text.IndexOf(sep);
        if (k < 0)
        {
            before = default;
            after = default;
            return false;
        }
        before = CopyOf(0, k);
        after = CopyOf(k + sep.Length, text.Length);
        return true;
    }

    /// <summary>
    /// Splits on <paramref name="separator"/>, preserving empty fields.
    /// An empty separator returns a single-element array containing this string.
    /// </summary>
    public Utf8String[] Split(Utf8String separator)
    {
        byte[]? sepBytes = separator._bytes;
        if (sepBytes is null) return [this];
        byte[]? bytes = _bytes;
        if (bytes is null) return [default];
        if (sepBytes.Length != 1) return SplitMulti(bytes, sepBytes);

        byte sb = sepBytes[0];
        int len = bytes.Length;
        if (len > 128) return SplitByteLong(bytes, sb);

        // Short single-byte split (<= 128 bytes): all match offsets fit in a
        // 128-byte stack buffer, avoiding ArrayPool and try/finally overhead.
        ref byte src = ref MemoryMarshal.GetArrayDataReference(bytes);
        Span<byte> posBuf = stackalloc byte[128];
        ref byte posRef = ref MemoryMarshal.GetReference(posBuf);
        int count = 0;
        int i = 0;

        if (Vector256.IsHardwareAccelerated && len >= Vector256<byte>.Count)
        {
            var vsep = Vector256.Create(sb);
            int limit = len - Vector256<byte>.Count;
            for (; i <= limit; i += Vector256<byte>.Count)
            {
                uint mask = Vector256.Equals(Vector256.LoadUnsafe(ref src, (nuint)i), vsep).ExtractMostSignificantBits();
                while (mask != 0)
                {
                    Unsafe.Add(ref posRef, count++) = (byte)(i + BitOperations.TrailingZeroCount(mask));
                    mask &= mask - 1;
                }
            }
        }
        if (Vector128.IsHardwareAccelerated && len - i >= Vector128<byte>.Count)
        {
            var vsep = Vector128.Create(sb);
            int limit = len - Vector128<byte>.Count;
            for (; i <= limit; i += Vector128<byte>.Count)
            {
                uint mask = Vector128.Equals(Vector128.LoadUnsafe(ref src, (nuint)i), vsep).ExtractMostSignificantBits();
                while (mask != 0)
                {
                    Unsafe.Add(ref posRef, count++) = (byte)(i + BitOperations.TrailingZeroCount(mask));
                    mask &= mask - 1;
                }
            }
        }
        for (; i < len; i++)
        {
            if (Unsafe.Add(ref src, (nint)(uint)i) == sb)
            {
                Unsafe.Add(ref posRef, count++) = (byte)i;
            }
        }

        if (count == 0) return [this];
        var fields = new Utf8String[count + 1];
        ref Utf8String dstFields = ref MemoryMarshal.GetArrayDataReference(fields);
        int start = 0;
        for (int n = 0; n < count; n++)
        {
            int end = Unsafe.Add(ref posRef, n);
            int flen = end - start;
            if (flen > 0)
            {
                Unsafe.Add(ref dstFields, n) = CopyFieldShort(ref src, start, flen);
            }
            start = end + 1;
        }
        int tail = len - start;
        if (tail > 0)
        {
            Unsafe.Add(ref dstFields, count) = CopyFieldShort(ref src, start, tail);
        }
        return fields;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Utf8String[] SplitByteLong(byte[] bytes, byte sep)
    {
        Span<int> stackIdx = stackalloc int[256];
        int[]? rented = null;
        Span<int> positions = stackIdx;
        int count = 0;
        int len = bytes.Length;
        ref byte src = ref MemoryMarshal.GetArrayDataReference(bytes);
        int i = 0;

        try
        {
            if (Vector256.IsHardwareAccelerated)
            {
                var vsep = Vector256.Create(sep);
                int limit = len - Vector256<byte>.Count;
                for (; i <= limit; i += Vector256<byte>.Count)
                {
                    uint mask = Vector256.Equals(Vector256.LoadUnsafe(ref src, (nuint)i), vsep).ExtractMostSignificantBits();
                    if (mask != 0)
                    {
                        if (count + 32 > positions.Length) positions = Utf8Ops.GrowInts(positions, ref rented);
                        ref int posRef = ref MemoryMarshal.GetReference(positions);
                        do
                        {
                            Unsafe.Add(ref posRef, count++) = i + BitOperations.TrailingZeroCount(mask);
                            mask &= mask - 1;
                        } while (mask != 0);
                    }
                }
            }
            else if (Vector128.IsHardwareAccelerated)
            {
                var vsep = Vector128.Create(sep);
                int limit = len - Vector128<byte>.Count;
                for (; i <= limit; i += Vector128<byte>.Count)
                {
                    uint mask = Vector128.Equals(Vector128.LoadUnsafe(ref src, (nuint)i), vsep).ExtractMostSignificantBits();
                    if (mask != 0)
                    {
                        if (count + 16 > positions.Length) positions = Utf8Ops.GrowInts(positions, ref rented);
                        ref int posRef = ref MemoryMarshal.GetReference(positions);
                        do
                        {
                            Unsafe.Add(ref posRef, count++) = i + BitOperations.TrailingZeroCount(mask);
                            mask &= mask - 1;
                        } while (mask != 0);
                    }
                }
            }
            for (; i < len; i++)
            {
                if (Unsafe.Add(ref src, (nint)(uint)i) == sep)
                {
                    if (count == positions.Length) positions = Utf8Ops.GrowInts(positions, ref rented);
                    positions[count++] = i;
                }
            }

            if (count == 0) return [this];
            var fields = new Utf8String[count + 1];
            ref Utf8String dstFields = ref MemoryMarshal.GetArrayDataReference(fields);
            ref int pRef = ref MemoryMarshal.GetReference(positions);
            int start = 0;
            for (int n = 0; n < count; n++)
            {
                int end = Unsafe.Add(ref pRef, n);
                int flen = end - start;
                if (flen > 0)
                {
                    Unsafe.Add(ref dstFields, n) = CopyField(ref src, start, flen);
                }
                start = end + 1;
            }
            int tail = len - start;
            if (tail > 0)
            {
                Unsafe.Add(ref dstFields, count) = CopyField(ref src, start, tail);
            }
            return fields;
        }
        finally
        {
            if (rented is not null) ArrayPool<int>.Shared.Return(rented);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Utf8String[] SplitMulti(byte[] bytes, byte[] sepBytes)
    {
        ReadOnlySpan<byte> text = bytes;
        ReadOnlySpan<byte> sep = sepBytes;
        Span<int> stackIdx = stackalloc int[128];
        int[]? rented = null;
        Span<int> positions = stackIdx;
        int count = 0;
        int pos = 0;

        try
        {
            while (true)
            {
                int k = text[pos..].IndexOf(sep);
                if (k < 0) break;
                if (count == positions.Length) positions = Utf8Ops.GrowInts(positions, ref rented);
                positions[count++] = pos + k;
                pos += k + sep.Length;
            }

            if (count == 0) return [this];
            var fields = new Utf8String[count + 1];
            ref byte src = ref MemoryMarshal.GetArrayDataReference(bytes);
            ref Utf8String dstFields = ref MemoryMarshal.GetArrayDataReference(fields);
            ref int pRef = ref MemoryMarshal.GetReference(positions);
            int start = 0;
            for (int n = 0; n < count; n++)
            {
                int end = Unsafe.Add(ref pRef, n);
                int flen = end - start;
                if (flen > 0)
                {
                    Unsafe.Add(ref dstFields, n) = CopyField(ref src, start, flen);
                }
                start = end + sep.Length;
            }
            int tail = text.Length - start;
            if (tail > 0)
            {
                Unsafe.Add(ref dstFields, count) = CopyField(ref src, start, tail);
            }
            return fields;
        }
        finally
        {
            if (rented is not null) ArrayPool<int>.Shared.Return(rented);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Utf8String CopyFieldShort(ref byte src, int start, int flen)
    {
        ref byte s = ref Unsafe.Add(ref src, (nint)(uint)start);
        if (flen == 1)
        {
            byte b = s;
            if (b < 128) return new(AsciiSingletons[b]);
        }
        var arr = new byte[flen];
        CopySmallOrBlock(ref MemoryMarshal.GetArrayDataReference(arr), ref s, flen);
        return new(arr);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Utf8String CopyField(ref byte src, int start, int flen)
    {
        ref byte s = ref Unsafe.Add(ref src, (nint)(uint)start);
        if (flen == 1)
        {
            byte b = s;
            if (b < 128) return new(AsciiSingletons[b]);
        }
        var arr = Utf8Ops.AllocBytes(flen);
        CopySmallOrBlock(ref MemoryMarshal.GetArrayDataReference(arr), ref s, flen);
        return new(arr);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopySmallOrBlock(ref byte dst, ref byte s, int flen)
    {
        if (flen <= 16)
        {
            if (flen >= 8)
            {
                Unsafe.WriteUnaligned(ref dst, Unsafe.ReadUnaligned<ulong>(ref s));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, flen - 8), Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref s, flen - 8)));
            }
            else if (flen >= 4)
            {
                Unsafe.WriteUnaligned(ref dst, Unsafe.ReadUnaligned<uint>(ref s));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, flen - 4), Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref s, flen - 4)));
            }
            else if (flen >= 2)
            {
                Unsafe.WriteUnaligned(ref dst, Unsafe.ReadUnaligned<ushort>(ref s));
                Unsafe.Add(ref dst, flen - 1) = Unsafe.Add(ref s, flen - 1);
            }
            else
            {
                dst = s;
            }
        }
        else
        {
            Unsafe.CopyBlockUnaligned(ref dst, ref s, (uint)flen);
        }
    }

    /// <summary>Enumerates split fields without allocating until <see cref="SplitEnumerator.Current"/> is read.</summary>
    public SplitEnumerator EnumerateSplit(Utf8String separator) => new(this, separator);

    /// <summary>Uppercases each scalar in the invariant culture; returns <c>this</c> if unchanged.</summary>
    public Utf8String ToUpperInvariant()
    {
        var r = Utf8Ops.MapCase(AsSpan(), upper: true);
        return r is null ? this : new(r);
    }

    /// <summary>Lowercases each scalar in the invariant culture; returns <c>this</c> if unchanged.</summary>
    public Utf8String ToLowerInvariant()
    {
        var r = Utf8Ops.MapCase(AsSpan(), upper: false);
        return r is null ? this : new(r);
    }

    /// <summary>Removes Unicode whitespace (<see cref="Rune.IsWhiteSpace"/>) from both ends.</summary>
    public Utf8String Trim() => TrimCopy(start: true, end: true);

    public Utf8String TrimStart() => TrimCopy(start: true, end: false);

    public Utf8String TrimEnd() => TrimCopy(start: false, end: true);

    private Utf8String TrimCopy(bool start, bool end)
    {
        var (lo, hi) = Utf8Ops.TrimBounds(AsSpan(), start, end);
        return CopyOf(lo, hi);
    }

    /// <summary>Reverses the Unicode scalars of this string.</summary>
    public Utf8String Reverse() => ByteLength <= 1 ? this : new(Utf8Ops.Reverse(AsSpan()));
}
