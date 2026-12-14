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

using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace BjoString;

/// <summary>
/// Opaque byte offset pointing at a scalar boundary (or the end) of a <see cref="Utf8String"/>.
/// </summary>
///
/// <remarks>
/// <para>
/// A cursor does not carry its string, so a cursor from another string may be passed.
/// Cursor steps validate range and lead-byte boundaries on non-ASCII bytes so a mismatched
/// cursor cannot produce invalid UTF-8 or read out of bounds.
/// </para>
/// </remarks>
[NonUserCode]
public readonly record struct StringCursor : IComparable<StringCursor>, IComparisonOperators<StringCursor, StringCursor, bool>
{
    // Offset must remain the only field so Unsafe.BitCast<int, StringCursor> is valid.
    internal int Offset { get; }

    internal StringCursor(int offset) => Offset = offset;

    /// <summary>Returns a cursor at the start of <paramref name="s"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StringCursor Start(Utf8String s) => default;

    /// <summary>Returns the past-the-end cursor for <paramref name="s"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StringCursor End(Utf8String s) => new(s.ByteLength);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool AtEnd(Utf8String s, StringCursor c) => c.Offset >= s.ByteLength;

    /// <summary>Decodes the scalar at <paramref name="c"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Rune Ref(Utf8String s, StringCursor c)
    {
        var b = s.Bytes;
        return Cursors.Ref(b!, b is null ? 0 : b.Length, c.Offset);
    }

    /// <summary>Advances <paramref name="c"/> to the next scalar.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StringCursor Next(Utf8String s, StringCursor c)
    {
        var b = s.Bytes;
        return Unsafe.BitCast<int, StringCursor>(Cursors.Next(b!, b is null ? 0 : b.Length, c.Offset));
    }

    /// <summary>Moves <paramref name="c"/> back to the previous scalar.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StringCursor Prev(Utf8String s, StringCursor c)
    {
        var b = s.Bytes;
        return Unsafe.BitCast<int, StringCursor>(Cursors.Prev(b, b is null ? 0 : b.Length, c.Offset));
    }

    /// <summary>Decodes the scalar at <paramref name="c"/> and returns it with the next cursor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (Rune, StringCursor) RefNext(Utf8String s, StringCursor c)
    {
        var b = s.Bytes;
        return Cursors.RefNext(b!, b is null ? 0 : b.Length, c.Offset);
    }

    /// <summary>Checks whether <paramref name="c"/> is at or past the end of <paramref name="b"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool AtEnd(StringBounds b, StringCursor c) => c.Offset >= b.Hi;

    /// <summary>Decodes the scalar at <paramref name="c"/> using hoisted bounds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Rune Ref(StringBounds b, StringCursor c) => Cursors.Ref(b.Bytes!, b.Hi, c.Offset);

    /// <summary>Advances <paramref name="c"/> to the next scalar using hoisted bounds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StringCursor Next(StringBounds b, StringCursor c) =>
        Unsafe.BitCast<int, StringCursor>(Cursors.Next(b.Bytes!, b.Hi, c.Offset));

    /// <summary>Moves <paramref name="c"/> back to the previous scalar using hoisted bounds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StringCursor Prev(StringBounds b, StringCursor c) =>
        Unsafe.BitCast<int, StringCursor>(Cursors.Prev(b.Bytes, b.Hi, c.Offset));

    /// <summary>Decodes the scalar at <paramref name="c"/> and returns the next cursor using hoisted bounds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (Rune, StringCursor) RefNext(StringBounds b, StringCursor c) =>
        Cursors.RefNext(b.Bytes!, b.Hi, c.Offset);

    public static Utf8String Substring(Utf8String s, StringCursor start, StringCursor end) =>
        s.Substring(start, end);

    /// <summary>Counts the Unicode scalars in <paramref name="s"/>.</summary>
    public static int Count(Utf8String s) => s.Count();

    public int CompareTo(StringCursor other) => Offset.CompareTo(other.Offset);

    public static bool operator <(StringCursor a, StringCursor b) => a.Offset < b.Offset;
    public static bool operator >(StringCursor a, StringCursor b) => a.Offset > b.Offset;
    public static bool operator <=(StringCursor a, StringCursor b) => a.Offset <= b.Offset;
    public static bool operator >=(StringCursor a, StringCursor b) => a.Offset >= b.Offset;

    public override string ToString() => $"#<string-cursor {Offset}>";
}

/// <summary>
/// Hoisted backing array and byte length of a <see cref="Utf8String"/> for loop-invariant cursor steps.
/// </summary>
[NonUserCode]
public readonly struct StringBounds
{
    internal readonly byte[]? Bytes;
    internal readonly int Hi;

    internal StringBounds(byte[]? bytes, int hi)
    {
        Bytes = bytes;
        Hi = hi;
    }

    /// <summary>Returns the hoisted bounds of <paramref name="s"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StringBounds Of(Utf8String s) => s.GetBounds();
}

/// <summary>
/// Low-level UTF-8 cursor stepping helpers over a validated byte array.
/// </summary>
[NonUserCode]
internal static class Cursors
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Rune Ref(byte[] s, int hi, int i)
    {
        if ((uint)i >= (uint)hi)
        {
            ThrowOutside("string-cursor-ref", i, hi);
        }
        uint b = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s), (nint)(uint)i);
        if (b >= 0x80)
        {
            if (b < 0xC2)
            {
                ThrowNotBoundary("string-cursor-ref");
            }
            ref byte p = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s), (nint)(uint)i);
            uint c1 = Unsafe.Add(ref p, 1) & 0x3Fu;
            if (b < 0xE0)
            {
                b = ((b & 0x1F) << 6) | c1;
            }
            else
            {
                uint c2 = Unsafe.Add(ref p, 2) & 0x3Fu;
                b = b < 0xF0
                    ? ((b & 0x0F) << 12) | (c1 << 6) | c2
                    : ((b & 0x07) << 18) | (c1 << 12) | (c2 << 6) | (Unsafe.Add(ref p, 3) & 0x3Fu);
            }
        }
        return Unsafe.BitCast<uint, Rune>(b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Next(byte[] s, int hi, int i)
    {
        if ((uint)i >= (uint)hi)
        {
            ThrowOutside("string-cursor-next", i, hi);
        }
        uint b = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s), (nint)(uint)i);
        if (b < 0x80)
        {
            return i + 1;
        }
        if (b < 0xC2)
        {
            ThrowNotBoundary("string-cursor-next");
        }
        return i + (b < 0xE0 ? 2 : b < 0xF0 ? 3 : 4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Prev(byte[]? s, int hi, int i)
    {
        if ((uint)(i - 1) >= (uint)hi)
        {
            ThrowBeforeStart(i);
        }
        ref byte p = ref MemoryMarshal.GetArrayDataReference(s!);
        i--;
        while (i > 0 && (Unsafe.Add(ref p, (nint)(uint)i) & 0xC0) == 0x80)
        {
            i--;
        }
        return i;
    }

    /// <summary>Decodes the scalar at <paramref name="i"/> and returns it with the next cursor in one register.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (Rune, StringCursor) RefNext(byte[] s, int hi, int i)
    {
        if ((uint)i >= (uint)hi)
        {
            ThrowOutside("string-cursor-ref+next", i, hi);
        }
        uint b = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s), (nint)(uint)i);
        if (b < 0x80)
        {
            i++;
        }
        else
        {
            if (b < 0xC2)
            {
                ThrowNotBoundary("string-cursor-ref+next");
            }
            ref byte p = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s), (nint)(uint)i);
            uint c1 = Unsafe.Add(ref p, 1) & 0x3Fu;
            if (b < 0xE0)
            {
                b = ((b & 0x1F) << 6) | c1;
                i += 2;
            }
            else
            {
                uint c2 = Unsafe.Add(ref p, 2) & 0x3Fu;
                if (b < 0xF0)
                {
                    b = ((b & 0x0F) << 12) | (c1 << 6) | c2;
                    i += 3;
                }
                else
                {
                    b = ((b & 0x07) << 18) | (c1 << 12) | (c2 << 6) | (Unsafe.Add(ref p, 3) & 0x3Fu);
                    i += 4;
                }
            }
        }
        (Rune, StringCursor) result = default;
        result.Item1 = Unsafe.BitCast<uint, Rune>(b);
        result.Item2 = Unsafe.BitCast<int, StringCursor>(i);
        return result;
    }

    /// <summary>
    /// Decodes the scalar at <paramref name="i"/> and returns it with the next byte offset.
    /// Caller must ensure <paramref name="i"/> is in bounds and on a valid UTF-8 scalar boundary.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (Rune, int) RefNextUnchecked(byte[] s, int i)
    {
        uint b = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s), (nint)(uint)i);
        if (b < 0x80)
        {
            i++;
        }
        else
        {
            ref byte p = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s), (nint)(uint)i);
            uint c1 = Unsafe.Add(ref p, 1) & 0x3Fu;
            if (b < 0xE0)
            {
                b = ((b & 0x1F) << 6) | c1;
                i += 2;
            }
            else
            {
                uint c2 = Unsafe.Add(ref p, 2) & 0x3Fu;
                if (b < 0xF0)
                {
                    b = ((b & 0x0F) << 12) | (c1 << 6) | c2;
                    i += 3;
                }
                else
                {
                    b = ((b & 0x07) << 18) | (c1 << 12) | (c2 << 6) | (Unsafe.Add(ref p, 3) & 0x3Fu);
                    i += 4;
                }
            }
        }
        (Rune, int) result = default;
        result.Item1 = Unsafe.BitCast<uint, Rune>(b);
        result.Item2 = i;
        return result;
    }

    /// <summary>Decodes the scalar at <paramref name="i"/> within <c>[lo, hi)</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Rune RefRange(byte[]? s, int lo, int hi, int i)
    {
        if (s is null || (uint)(i - lo) >= (uint)(hi - lo) || (uint)i >= (uint)s.Length)
        {
            ThrowOutsideRange("slice-cursor-ref", i, lo, hi);
        }
        uint b = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s), (nint)(uint)i);
        if (b >= 0x80)
        {
            if (b < 0xC2)
            {
                ThrowNotBoundary("slice-cursor-ref");
            }
            ref byte p = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s), (nint)(uint)i);
            uint c1 = Unsafe.Add(ref p, 1) & 0x3Fu;
            if (b < 0xE0)
            {
                b = ((b & 0x1F) << 6) | c1;
            }
            else
            {
                uint c2 = Unsafe.Add(ref p, 2) & 0x3Fu;
                b = b < 0xF0
                    ? ((b & 0x0F) << 12) | (c1 << 6) | c2
                    : ((b & 0x07) << 18) | (c1 << 12) | (c2 << 6) | (Unsafe.Add(ref p, 3) & 0x3Fu);
            }
        }
        return Unsafe.BitCast<uint, Rune>(b);
    }

    /// <summary>Advances <paramref name="i"/> to the next scalar within <c>[lo, hi)</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int NextRange(byte[]? s, int lo, int hi, int i)
    {
        if (s is null || (uint)(i - lo) >= (uint)(hi - lo) || (uint)i >= (uint)s.Length)
        {
            ThrowOutsideRange("slice-cursor-next", i, lo, hi);
        }
        uint b = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s), (nint)(uint)i);
        if (b < 0x80)
        {
            return i + 1;
        }
        if (b < 0xC2)
        {
            ThrowNotBoundary("slice-cursor-next");
        }
        return i + (b < 0xE0 ? 2 : b < 0xF0 ? 3 : 4);
    }

    /// <summary>Moves <paramref name="i"/> back to the previous scalar within <c>[lo, hi]</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int PrevRange(byte[]? s, int lo, int hi, int i)
    {
        if (s is null || (uint)(i - lo - 1) >= (uint)(hi - lo) || (uint)(i - 1) >= (uint)s.Length)
        {
            ThrowBeforeRangeStart(i, lo);
        }
        int min = lo < 0 ? 0 : lo;
        ref byte p = ref MemoryMarshal.GetArrayDataReference(s);
        i--;
        while (i > min && (Unsafe.Add(ref p, (nint)(uint)i) & 0xC0) == 0x80)
        {
            i--;
        }
        return i;
    }

    /// <summary>Decodes the scalar at <paramref name="i"/> within <c>[lo, hi)</c> and returns it with the next cursor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (Rune, StringCursor) RefNextRange(byte[]? s, int lo, int hi, int i)
    {
        if (s is null || (uint)(i - lo) >= (uint)(hi - lo) || (uint)i >= (uint)s.Length)
        {
            ThrowOutsideRange("slice-cursor-ref+next", i, lo, hi);
        }
        uint b = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s), (nint)(uint)i);
        if (b < 0x80)
        {
            i++;
        }
        else
        {
            if (b < 0xC2)
            {
                ThrowNotBoundary("slice-cursor-ref+next");
            }
            ref byte p = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s), (nint)(uint)i);
            uint c1 = Unsafe.Add(ref p, 1) & 0x3Fu;
            if (b < 0xE0)
            {
                b = ((b & 0x1F) << 6) | c1;
                i += 2;
            }
            else
            {
                uint c2 = Unsafe.Add(ref p, 2) & 0x3Fu;
                if (b < 0xF0)
                {
                    b = ((b & 0x0F) << 12) | (c1 << 6) | c2;
                    i += 3;
                }
                else
                {
                    b = ((b & 0x07) << 18) | (c1 << 12) | (c2 << 6) | (Unsafe.Add(ref p, 3) & 0x3Fu);
                    i += 4;
                }
            }
        }
        (Rune, StringCursor) result = default;
        result.Item1 = Unsafe.BitCast<uint, Rune>(b);
        result.Item2 = Unsafe.BitCast<int, StringCursor>(i);
        return result;
    }

    /// <summary>Checks whether byte offset <paramref name="i"/> is in <c>[0, s.Length]</c> and on a scalar boundary.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsBoundary(ReadOnlySpan<byte> s, int i) =>
        (uint)i <= (uint)s.Length && (i == s.Length || !Utf8Ops.IsContinuation(s[i]));

    [DoesNotReturn]
    internal static void ThrowOutside(string op, int i, int hi) => throw Outside(op, i, hi);

    [DoesNotReturn]
    private static void ThrowBeforeStart(int i) => throw BeforeStart(i);

    [DoesNotReturn]
    public static void ThrowNotBoundary(string op) => throw NotBoundary(op);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ArgumentOutOfRangeException Outside(string op, int i, int hi) =>
        new("c", i >= hi
            ? $"{op}: the cursor is at the end of the string. Guard with (string-cursor-end? s c)."
            : $"{op}: the cursor is outside the string.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ArgumentOutOfRangeException BeforeStart(int i) =>
        new("c", i <= 0
            ? "string-cursor-prev: the cursor is at the start of the string."
            : "string-cursor-prev: the cursor is outside the string.");

    [DoesNotReturn]
    private static void ThrowOutsideRange(string op, int i, int lo, int hi) => throw OutsideRange(op, i, lo, hi);

    [DoesNotReturn]
    private static void ThrowBeforeRangeStart(int i, int lo) => throw BeforeRangeStart(i, lo);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ArgumentOutOfRangeException OutsideRange(string op, int i, int lo, int hi) =>
        new("c", i >= hi
            ? $"{op}: the cursor is at the end of the slice. Guard with (slice-cursor-end? sl c)."
            : i < lo
                ? $"{op}: the cursor is before the start of the slice."
                : $"{op}: the cursor is outside the slice.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ArgumentOutOfRangeException BeforeRangeStart(int i, int lo) =>
        new("c", i <= lo
            ? "slice-cursor-prev: the cursor is at the start of the slice."
            : "slice-cursor-prev: the cursor is outside the slice.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ArgumentException NotBoundary(string op) =>
        new($"{op}: the cursor is not on a character boundary of this string; was it made from another string?", "c");
}
