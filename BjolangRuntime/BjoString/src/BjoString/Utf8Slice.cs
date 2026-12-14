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
using System.Text;

namespace BjoString;

/// <summary>
/// A zero-allocation, validated UTF-8 view over a subrange of a <see cref="Utf8String"/>'s backing array.
/// Cursors are source-relative offsets in <c>[Start, End]</c>; empty slices release the backing array reference
/// while preserving their cursor offset.
/// </summary>
[NonUserCode]
public readonly struct Utf8Slice : IEquatable<Utf8Slice>, IComparable<Utf8Slice>, IComparable
{
    private readonly byte[]? _bytes;
    private readonly int _start;
    private readonly int _end;

    public static Utf8Slice Empty => default;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Utf8Slice(byte[]? bytes, int start, int end)
    {
        _bytes = start == end ? null : bytes;
        _start = start;
        _end = end;
    }

    internal byte[]? Bytes
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _bytes;
    }

    internal int StartOffset
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _start;
    }

    internal int EndOffset
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _end;
    }

    /// <summary>Returns true if this slice has zero bytes.</summary>
    public bool IsEmpty
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _bytes is null;
    }

    /// <summary>Returns the number of UTF-8 bytes in this slice.</summary>
    public int ByteLength
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _end - _start;
    }

    /// <summary>Returns the source-relative start cursor of this slice.</summary>
    public StringCursor Start
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(_start);
    }

    /// <summary>Returns the source-relative end cursor of this slice.</summary>
    public StringCursor End
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(_end);
    }

    /// <summary>Wraps the entire <paramref name="s"/> as a slice without copying.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Utf8Slice FromString(Utf8String s) =>
        s.Bytes is { } b ? new(b, 0, b.Length) : default;

    /// <summary>
    /// Creates a slice over <c>[start, end)</c> of <paramref name="s"/> without copying.
    /// Throws if either cursor is out of range, inverted, or not on a UTF-8 scalar boundary.
    /// </summary>
    public static Utf8Slice FromString(Utf8String s, StringCursor start, StringCursor end)
    {
        var bytes = s.Bytes;
        int len = bytes is null ? 0 : bytes.Length;
        int a = start.Offset, b = end.Offset;
        if ((uint)a > (uint)len || (uint)b > (uint)len)
        {
            throw new ArgumentOutOfRangeException(nameof(start), "The cursor is outside the string.");
        }
        if (a > b)
        {
            throw new ArgumentException("The start cursor is after the end cursor.", nameof(start));
        }
        var span = (ReadOnlySpan<byte>)bytes;
        if (!Cursors.IsBoundary(span, a) || !Cursors.IsBoundary(span, b))
        {
            throw new ArgumentException("A cursor is not on a character boundary of this string.");
        }
        return new(bytes, a, b);
    }

    /// <summary>
    /// Creates a slice over byte range <c>[start, start + length)</c> of <paramref name="s"/> without copying.
    /// Rejects out-of-range offsets and mid-scalar boundaries so invalid UTF-8 can never be constructed.
    /// </summary>
    public static Utf8Slice FromBytes(Utf8String s, int start, int length)
    {
        var bytes = s.Bytes;
        int total = bytes is null ? 0 : bytes.Length;
        if ((uint)start > (uint)total || (uint)length > (uint)(total - start))
        {
            throw new ArgumentOutOfRangeException(nameof(start), "The byte range is outside the string.");
        }
        int end = start + length;
        var span = (ReadOnlySpan<byte>)bytes;
        if (!Cursors.IsBoundary(span, start) || !Cursors.IsBoundary(span, end))
        {
            throw new ArgumentException("The byte range does not start and end on character boundaries.");
        }
        return new(bytes, start, end);
    }

    /// <summary>
    /// Narrows this slice to source-relative cursors <c>[start, end)</c> without copying.
    /// </summary>
    public Utf8Slice Sub(StringCursor start, StringCursor end)
    {
        var bytes = _bytes;
        int sLo = _start, sHi = _end;
        int a = start.Offset, b = end.Offset;
        if (a < sLo || a > sHi || b < sLo || b > sHi)
        {
            throw new ArgumentOutOfRangeException(nameof(start), "The cursor is outside the slice.");
        }
        if (a > b)
        {
            throw new ArgumentException("The start cursor is after the end cursor.", nameof(start));
        }
        if (a == b)
        {
            return new(null, a, a);
        }
        if (bytes is null || (uint)sHi > (uint)bytes.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(start), "The slice bounds are outside the backing array.");
        }
        var span = new ReadOnlySpan<byte>(bytes, sLo, sHi - sLo);
        if (!Cursors.IsBoundary(span, a - sLo) || !Cursors.IsBoundary(span, b - sLo))
        {
            throw new ArgumentException("A cursor is not on a character boundary of this slice.");
        }
        return new(bytes, a, b);
    }

    /// <summary>
    /// Validates iterator-supplied offsets <c>[a, b)</c> against this slice and its backing array
    /// before constructing a sub-slice, preventing out-of-bounds reads from mismatched cursors or torn structs.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Utf8Slice CheckedSubOffsets(int a, int b)
    {
        var bytes = _bytes;
        int sLo = _start, sHi = _end;
        if (a < sLo || b < a || b > sHi)
        {
            throw new ArgumentOutOfRangeException(nameof(a), "The iterator cursor does not match this slice.");
        }
        if (a == b)
        {
            return new(null, a, a);
        }
        if (bytes is null || (uint)b > (uint)bytes.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(a), "The iterator cursor is outside the backing array.");
        }
        if (Utf8Ops.IsContinuation(bytes[a]) || (b < bytes.Length && Utf8Ops.IsContinuation(bytes[b])))
        {
            throw new ArgumentException("The iterator cursor is not on a character boundary of this slice.");
        }
        return new(bytes, a, b);
    }

    /// <summary>
    /// Validates and extracts the backing array and bounds so unchecked walkers (<see cref="RuneEnumerator"/>,
    /// <c>StringWalk</c>) remain memory-safe even if this struct was read concurrently.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetValidatedBounds(out byte[]? bytes, out int start, out int end)
    {
        bytes = _bytes;
        start = _start;
        end = _end;
        if (bytes is null)
        {
            return false;
        }
        if ((uint)start > (uint)end || (uint)end > (uint)bytes.Length ||
            (start < end && Utf8Ops.IsContinuation(bytes[start])))
        {
            throw new ArgumentOutOfRangeException(nameof(start), "The slice bounds are outside the backing array.");
        }
        return start < end;
    }

    /// <summary>
    /// Narrows this slice by slice-relative byte offset and length, rejecting invalid UTF-8 boundaries.
    /// </summary>
    public Utf8Slice SubBytes(int start, int length)
    {
        int total = _end - _start;
        if ((uint)start > (uint)total || (uint)length > (uint)(total - start))
        {
            throw new ArgumentOutOfRangeException(nameof(start), "The byte range is outside the slice.");
        }
        int end = start + length;
        var span = AsSpan();
        if (!Cursors.IsBoundary(span, start) || !Cursors.IsBoundary(span, end))
        {
            throw new ArgumentException("The byte range does not start and end on character boundaries.");
        }
        return new(_bytes, _start + start, _start + end);
    }

    /// <summary>Materializes an independent <see cref="Utf8String"/>; avoids copying if empty or whole.</summary>
    public Utf8String ToUtf8String()
    {
        var bytes = _bytes;
        if (bytes is null) return default;
        if (_start == 0 && _end == bytes.Length) return new(bytes);
        int len = _end - _start;
        byte[] copy = Utf8Ops.AllocBytes(len);
        Buffer.BlockCopy(bytes, _start, copy, 0, len);
        return new(copy);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> AsSpan() =>
        _bytes is null ? default : new ReadOnlySpan<byte>(_bytes, _start, _end - _start);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlyMemory<byte> AsMemory() =>
        _bytes is null ? default : new ReadOnlyMemory<byte>(_bytes, _start, _end - _start);

    /// <summary>Returns the byte at 0-based <paramref name="index"/> within this slice.</summary>
    public byte ByteAt(int index) => AsSpan()[index];

    /// <summary>Counts the Unicode scalars in this slice using SIMD.</summary>
    public int Count() => Utf8Ops.CountScalars(AsSpan());

    public bool IsAscii() => Ascii.IsValid(AsSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RuneEnumerator EnumerateRunes() =>
        TryGetValidatedBounds(out var bytes, out int start, out int end)
            ? new(bytes, start, end)
            : default;

    // --- Cursor operations --------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool AtEnd(StringCursor c) => c.Offset >= _end;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Rune Ref(StringCursor c) => Cursors.RefRange(_bytes, _start, _end, c.Offset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public StringCursor Next(StringCursor c) =>
        Unsafe.BitCast<int, StringCursor>(Cursors.NextRange(_bytes, _start, _end, c.Offset));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public StringCursor Prev(StringCursor c) =>
        Unsafe.BitCast<int, StringCursor>(Cursors.PrevRange(_bytes, _start, _end, c.Offset));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public (Rune, StringCursor) RefNext(StringCursor c) =>
        Cursors.RefNextRange(_bytes, _start, _end, c.Offset);

    // --- Trimming -----------------------------------------------------------

    public Utf8Slice Trim() => TrimRange(start: true, end: true);

    public Utf8Slice TrimStart() => TrimRange(start: true, end: false);

    public Utf8Slice TrimEnd() => TrimRange(start: false, end: true);

    private Utf8Slice TrimRange(bool start, bool end)
    {
        if (_bytes is null) return this;
        var (lo, hi) = Utf8Ops.TrimBounds(AsSpan(), start, end);
        return new(_bytes, _start + lo, _start + hi);
    }

    // --- Taking and dropping characters -------------------------------------

    /// <summary>Returns the first <paramref name="count"/> Unicode scalars without copying.</summary>
    public Utf8Slice Take(int count)
    {
        var bytes = _bytes;
        int start = _start, end = _end;
        if (count <= 0 || bytes is null) return new(null, start, start);
        int clampedStart = (uint)start <= (uint)bytes.Length ? start : bytes.Length;
        return new(bytes, clampedStart, ForwardAtMost(bytes, clampedStart, end, count));
    }

    /// <summary>Drops the first <paramref name="count"/> Unicode scalars without copying.</summary>
    public Utf8Slice Drop(int count)
    {
        var bytes = _bytes;
        int start = _start, end = _end;
        if (count <= 0 || bytes is null) return this;
        int limit = (uint)end <= (uint)bytes.Length ? end : bytes.Length;
        int clampedStart = (uint)start <= (uint)limit ? start : limit;
        return new(bytes, ForwardAtMost(bytes, clampedStart, limit, count), limit);
    }

    /// <summary>Returns the last <paramref name="count"/> Unicode scalars without copying.</summary>
    public Utf8Slice TakeRight(int count)
    {
        var bytes = _bytes;
        int start = _start, end = _end;
        if (count <= 0 || bytes is null) return new(null, end, end);
        int limit = (uint)end <= (uint)bytes.Length ? end : bytes.Length;
        return new(bytes, BackAtMost(bytes, start, limit, count), limit);
    }

    /// <summary>Drops the last <paramref name="count"/> Unicode scalars without copying.</summary>
    public Utf8Slice DropRight(int count)
    {
        var bytes = _bytes;
        int start = _start, end = _end;
        if (count <= 0 || bytes is null) return this;
        int limit = (uint)end <= (uint)bytes.Length ? end : bytes.Length;
        int clampedStart = (uint)start <= (uint)limit ? start : limit;
        return new(bytes, clampedStart, BackAtMost(bytes, clampedStart, limit, count));
    }

    private static int ForwardAtMost(byte[] bytes, int start, int end, int count)
    {
        int limit = (uint)end <= (uint)bytes.Length ? end : bytes.Length;
        int i = (uint)start <= (uint)limit ? start : limit;
        ref byte r = ref MemoryMarshal.GetArrayDataReference(bytes);
        while (count > 0 && i < limit)
        {
            byte b = Unsafe.Add(ref r, (nint)(uint)i);
            int w = b < 0x80 ? 1 : b < 0xE0 ? 2 : b < 0xF0 ? 3 : 4;
            if (w > limit - i) break;
            i += w;
            count--;
        }
        return i;
    }

    private static int BackAtMost(byte[] bytes, int start, int end, int count)
    {
        int limit = (uint)end <= (uint)bytes.Length ? end : bytes.Length;
        int min = (uint)start <= (uint)limit ? start : 0;
        int i = limit;
        ref byte r = ref MemoryMarshal.GetArrayDataReference(bytes);
        while (count > 0 && i > min)
        {
            i--;
            while (i > min && (Unsafe.Add(ref r, (nint)(uint)i) & 0xC0) == 0x80)
            {
                i--;
            }
            count--;
        }
        return i;
    }

    // --- Search & split -----------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool StartsWith(ReadOnlySpan<byte> value) => AsSpan().StartsWith(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool StartsWith(Utf8String value) => StartsWith(value.AsSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool StartsWith(Utf8Slice value) => StartsWith(value.AsSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool EndsWith(ReadOnlySpan<byte> value) => AsSpan().EndsWith(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool EndsWith(Utf8String value) => EndsWith(value.AsSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool EndsWith(Utf8Slice value) => EndsWith(value.AsSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(ReadOnlySpan<byte> value) => AsSpan().IndexOf(value) >= 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(Utf8String value) => Contains(value.AsSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(Utf8Slice value) => Contains(value.AsSpan());

    /// <summary>Returns the source-relative cursor of the first occurrence of <paramref name="needle"/>, or null.</summary>
    public StringCursor? IndexOf(ReadOnlySpan<byte> needle)
    {
        if (needle.IsEmpty) return Start;
        int k = AsSpan().IndexOf(needle);
        return k < 0 ? null : new StringCursor(_start + k);
    }

    public StringCursor? IndexOf(Utf8String needle) => IndexOf(needle.AsSpan());

    public StringCursor? IndexOf(Utf8Slice needle) => IndexOf(needle.AsSpan());

    /// <summary>Returns the source-relative cursor of the last occurrence of <paramref name="needle"/>, or null.</summary>
    public StringCursor? LastIndexOf(ReadOnlySpan<byte> needle)
    {
        if (needle.IsEmpty) return End;
        int k = AsSpan().LastIndexOf(needle);
        return k < 0 ? null : new StringCursor(_start + k);
    }

    public StringCursor? LastIndexOf(Utf8String needle) => LastIndexOf(needle.AsSpan());

    public StringCursor? LastIndexOf(Utf8Slice needle) => LastIndexOf(needle.AsSpan());

    /// <summary>Returns the first cursor at or after <paramref name="from"/> matching any scalar in <paramref name="chars"/>.</summary>
    public StringCursor? IndexOfAny(Utf8String chars, StringCursor from)
    {
        int at = ValidateSearchFrom(from, out var bytes, out int end);
        if (chars.IsEmpty || bytes is null || at == end) return null;
        var tail = new ReadOnlySpan<byte>(bytes, at, end - at);
        int k = Utf8Ops.AsciiSet(chars) is { } ascii
            ? tail.IndexOfAny(ascii)
            : Utf8Ops.IndexOfAnyRune(tail, chars.AsSpan());
        return k < 0 ? null : new StringCursor(at + k);
    }

    /// <summary>Returns the first cursor at or after <paramref name="from"/> matching any scalar in <paramref name="chars"/>.</summary>
    public StringCursor? IndexOfAny(Utf8Slice chars, StringCursor from)
    {
        int at = ValidateSearchFrom(from, out var bytes, out int end);
        var needle = chars.AsSpan();
        if (needle.IsEmpty || bytes is null || at == end) return null;
        var tail = new ReadOnlySpan<byte>(bytes, at, end - at);
        int k = Ascii.IsValid(needle)
            ? tail.IndexOfAny(needle)
            : Utf8Ops.IndexOfAnyRune(tail, needle);
        return k < 0 ? null : new StringCursor(at + k);
    }

    private int ValidateSearchFrom(StringCursor from, out byte[]? bytes, out int end)
    {
        bytes = _bytes;
        int start = _start;
        end = _end;
        int at = from.Offset;
        if (at < start || at > end)
        {
            throw new ArgumentOutOfRangeException(nameof(from), "The cursor is outside the slice.");
        }
        if (at < end)
        {
            if (bytes is null || (uint)end > (uint)bytes.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(from), "The slice bounds are outside the backing array.");
            }
            if (Utf8Ops.IsContinuation(bytes[at]))
            {
                throw new ArgumentException("The cursor is not on a character boundary of this slice.", nameof(from));
            }
        }
        return at;
    }

    /// <summary>Splits at the first occurrence of <paramref name="separator"/> without allocating.</summary>
    public bool TrySplitOnce(ReadOnlySpan<byte> separator, out Utf8Slice before, out Utf8Slice after)
    {
        if (separator.IsEmpty)
        {
            before = new(null, _start, _start);
            after = this;
            return true;
        }
        int k = separator.Length == 1
            ? AsSpan().IndexOf(separator[0])
            : AsSpan().IndexOf(separator);
        if (k < 0)
        {
            before = default;
            after = default;
            return false;
        }
        before = new(_bytes, _start, _start + k);
        after = new(_bytes, _start + k + separator.Length, _end);
        return true;
    }

    public bool TrySplitOnce(Utf8String separator, out Utf8Slice before, out Utf8Slice after) =>
        TrySplitOnce(separator.AsSpan(), out before, out after);

    public bool TrySplitOnce(Utf8Slice separator, out Utf8Slice before, out Utf8Slice after) =>
        TrySplitOnce(separator.AsSpan(), out before, out after);

    // --- Equality, ordering, hashing ----------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(Utf8Slice other) =>
        (ReferenceEquals(_bytes, other._bytes) && _start == other._start && _end == other._end)
        || AsSpan().SequenceEqual(other.AsSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(Utf8String other) => AsSpan().SequenceEqual(other.AsSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContentEquals(ReadOnlySpan<byte> utf8) => AsSpan().SequenceEqual(utf8);

    public override bool Equals(object? obj) => obj is Utf8Slice s && Equals(s);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override int GetHashCode() => Utf8Ops.Hash(AsSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int CompareTo(Utf8Slice other) => Utf8Ops.Compare(AsSpan(), other.AsSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int CompareTo(Utf8String other) => Utf8Ops.Compare(AsSpan(), other.AsSpan());

    int IComparable.CompareTo(object? obj) => obj switch
    {
        null => 1,
        Utf8Slice s => CompareTo(s),
        _ => throw new ArgumentException("Not a Utf8Slice.", nameof(obj)),
    };

    public static bool operator ==(Utf8Slice a, Utf8Slice b) => a.Equals(b);
    public static bool operator !=(Utf8Slice a, Utf8Slice b) => !a.Equals(b);
    public static bool operator <(Utf8Slice a, Utf8Slice b) => a.CompareTo(b) < 0;
    public static bool operator >(Utf8Slice a, Utf8Slice b) => a.CompareTo(b) > 0;
    public static bool operator <=(Utf8Slice a, Utf8Slice b) => a.CompareTo(b) <= 0;
    public static bool operator >=(Utf8Slice a, Utf8Slice b) => a.CompareTo(b) >= 0;

    public override string ToString() => _bytes is null ? "" : Encoding.UTF8.GetString(AsSpan());
}

/// <summary>
/// Immutable 12-byte cursor for zero-allocation split iteration over a <see cref="Utf8Slice"/>.
/// </summary>
[NonUserCode]
public readonly struct SplitSliceCursor
{
    private readonly int _start;
    private readonly int _end;
    private readonly int _next;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private SplitSliceCursor(int start, int end, int next)
    {
        _start = start;
        _end = end;
        _next = next;
    }

    public bool IsDone
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _start < 0;
    }

    /// <summary>Returns the cursor positioned on the first split field of <paramref name="source"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SplitSliceCursor Start(Utf8Slice source, ReadOnlySpan<byte> separator)
    {
        if (separator.IsEmpty || source.IsEmpty)
        {
            return new(source.StartOffset, source.EndOffset, -1);
        }
        var span = source.AsSpan();
        int k = separator.Length == 1
            ? span.IndexOf(separator[0])
            : span.IndexOf(separator);
        return k < 0
            ? new(source.StartOffset, source.EndOffset, -1)
            : new(source.StartOffset, source.StartOffset + k, source.StartOffset + k + separator.Length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SplitSliceCursor Start(Utf8Slice source, Utf8String separator) =>
        Start(source, separator.AsSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SplitSliceCursor Start(Utf8Slice source, Utf8Slice separator) =>
        Start(source, separator.AsSpan());

    /// <summary>Returns the current field slice after validating offsets against <paramref name="source"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Utf8Slice Current(Utf8Slice source) => source.CheckedSubOffsets(_start, _end);

    /// <summary>Advances to the next split field or returns a completed cursor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SplitSliceCursor Advance(Utf8Slice source, ReadOnlySpan<byte> separator)
    {
        int pos = _next;
        if (pos < 0)
        {
            return new(-1, 0, -1);
        }
        int sLo = source.StartOffset, end = source.EndOffset;
        if (pos < sLo || pos > end)
        {
            throw new ArgumentOutOfRangeException(nameof(source), "The iterator cursor does not match this slice.");
        }
        if (pos == end)
        {
            return new(end, end, -1);
        }
        var bytes = source.Bytes;
        if (bytes is null || (uint)end > (uint)bytes.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(source), "The slice bounds are outside the backing array.");
        }
        if (Utf8Ops.IsContinuation(bytes[pos]))
        {
            throw new ArgumentException("The iterator cursor is not on a character boundary of this slice.");
        }
        var tail = new ReadOnlySpan<byte>(bytes, pos, end - pos);
        int k = separator.Length == 1
            ? tail.IndexOf(separator[0])
            : tail.IndexOf(separator);
        return k < 0
            ? new(pos, end, -1)
            : new(pos, pos + k, pos + k + separator.Length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SplitSliceCursor Advance(Utf8Slice source, Utf8String separator) =>
        Advance(source, separator.AsSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SplitSliceCursor Advance(Utf8Slice source, Utf8Slice separator) =>
        Advance(source, separator.AsSpan());
}

/// <summary>
/// Immutable 12-byte cursor for zero-allocation line iteration over a <see cref="Utf8Slice"/>.
/// Splits on <c>\n</c> and strips a preceding <c>\r</c>; a trailing newline does not yield an extra empty line.
/// </summary>
[NonUserCode]
public readonly struct LineSliceCursor
{
    private readonly int _start;
    private readonly int _end;
    private readonly int _next;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private LineSliceCursor(int start, int end, int next)
    {
        _start = start;
        _end = end;
        _next = next;
    }

    public bool IsDone
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _start < 0;
    }

    /// <summary>Returns the cursor positioned on the first line of <paramref name="source"/>, or done if empty.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LineSliceCursor Start(Utf8Slice source) =>
        source.IsEmpty ? new(-1, 0, -1) : Step(source, source.StartOffset);

    /// <summary>Returns the current line slice after validating offsets against <paramref name="source"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Utf8Slice Current(Utf8Slice source) => source.CheckedSubOffsets(_start, _end);

    /// <summary>Advances to the next line or returns a completed cursor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LineSliceCursor Advance(Utf8Slice source)
    {
        int pos = _next;
        if (pos < 0)
        {
            return new(-1, 0, -1);
        }
        if (pos < source.StartOffset || pos > source.EndOffset)
        {
            throw new ArgumentOutOfRangeException(nameof(source), "The iterator cursor does not match this slice.");
        }
        return Step(source, pos);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static LineSliceCursor Step(Utf8Slice source, int pos)
    {
        int end = source.EndOffset;
        if (pos >= end)
        {
            return new(-1, 0, -1);
        }
        var bytes = source.Bytes;
        if (bytes is null || (uint)end > (uint)bytes.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(source), "The slice bounds are outside the backing array.");
        }
        if (Utf8Ops.IsContinuation(bytes[pos]))
        {
            throw new ArgumentException("The iterator cursor is not on a character boundary of this slice.");
        }
        var tail = new ReadOnlySpan<byte>(bytes, pos, end - pos);
        int k = tail.IndexOf((byte)'\n');
        if (k < 0)
        {
            return new(pos, end, -1);
        }
        int lineEnd = pos + k;
        int next = lineEnd + 1;
        if (lineEnd > pos && bytes[lineEnd - 1] == (byte)'\r')
        {
            lineEnd--;
        }
        return new(pos, lineEnd, next);
    }
}
