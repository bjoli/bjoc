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
using System.ComponentModel;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;

namespace BjoString;

/// <summary>
/// Immutable UTF-8 string of valid Unicode scalars (Bjolang's <c>string</c>).
/// </summary>
///
/// <remarks>
/// <para>
/// Backed by a single <c>byte[]?</c> reference (<c>null</c> for the empty string),
/// so a <see cref="Utf8String"/> is pointer-sized and atomic to copy or assign.
/// Every constructor validates UTF-8, replaces invalid sequences with U+FFFD, or
/// builds from already-valid UTF-8.
/// </para>
/// <para>
/// Ordering is unsigned byte order, which equals Unicode scalar order for valid UTF-8.
/// </para>
/// </remarks>
[DebuggerDisplay("{ToString(),nq}")]
public readonly partial struct Utf8String :
    IEquatable<Utf8String>, IComparable<Utf8String>, IComparable,
    IComparisonOperators<Utf8String, Utf8String, bool>
{
    /// <summary>Cached 1-byte arrays for ASCII scalars so <see cref="FromRune"/> avoids allocating.</summary>
    private static readonly byte[][] AsciiSingletons = CreateAsciiSingletons();

    private static byte[][] CreateAsciiSingletons()
    {
        var table = new byte[128][];
        for (int i = 0; i < 128; i++) table[i] = [(byte)i];
        return table;
    }

    /// <summary>Whole valid UTF-8 byte array, or <c>null</c> for the empty string.</summary>
    private readonly byte[]? _bytes;

    /// <summary>Decoded text for debuggers that inspect properties (such as netcoredbg).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string DebugText => ToString();

    /// <summary>Wraps valid UTF-8 bytes that will not be mutated; normalizes empty arrays to <c>null</c>.</summary>
    internal Utf8String(byte[]? bytes) => _bytes = bytes is { Length: > 0 } ? bytes : null;

    public static Utf8String Empty => default;

    /// <summary>Converts a .NET UTF-16 string to UTF-8, replacing unpaired surrogates with U+FFFD.</summary>
    public static Utf8String FromUtf16(string s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return s.Length == 0 ? default : new(Utf8Ops.FromUtf16(s));
    }

    /// <summary>Converts UTF-16 code units to UTF-8, replacing unpaired surrogates with U+FFFD.</summary>
    public static Utf8String FromUtf16(ReadOnlySpan<char> s) => s.IsEmpty ? default : new(Utf8Ops.FromUtf16(s));

    /// <summary>Copies validated UTF-8 bytes, throwing if the input is not valid UTF-8.</summary>
    public static Utf8String FromUtf8(ReadOnlySpan<byte> utf8)
    {
        if (!Utf8.IsValid(utf8))
        {
            throw new ArgumentException("The bytes are not valid UTF-8.", nameof(utf8));
        }
        return utf8.IsEmpty ? default : new(utf8.ToArray());
    }

    public static bool TryFromUtf8(ReadOnlySpan<byte> utf8, out Utf8String result)
    {
        if (!Utf8.IsValid(utf8))
        {
            result = default;
            return false;
        }
        result = utf8.IsEmpty ? default : new(utf8.ToArray());
        return true;
    }

    /// <summary>
    /// A string whose bytes are <paramref name="utf8"/> itself, not a copy.
    /// False if they are not valid UTF-8. Nothing else may hold the array: a
    /// write to it afterwards would change the string.
    /// </summary>
    public static bool TryAdoptUtf8(byte[] utf8, out Utf8String result)
    {
        if (!Utf8.IsValid(utf8))
        {
            result = default;
            return false;
        }
        result = new(utf8);
        return true;
    }

    /// <summary>Copies UTF-8 bytes, replacing every invalid sequence with U+FFFD.</summary>
    public static Utf8String FromUtf8Lossy(ReadOnlySpan<byte> utf8) => utf8.IsEmpty ? default : new(Utf8Ops.Lossy(utf8));

    public static Utf8String FromRune(Rune r)
    {
        if (r.Value < 128) return new(AsciiSingletons[r.Value]);
        var bytes = new byte[r.Utf8SequenceLength];
        r.EncodeToUtf8(bytes);
        return new(bytes);
    }

    /// <summary>
    /// Creates a string of <paramref name="byteLength"/> bytes populated in place by
    /// <paramref name="action"/> and validates that the written bytes are valid UTF-8.
    /// </summary>
    public static Utf8String Create<TState>(int byteLength, TState state, SpanAction<byte, TState> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (byteLength == 0) return default;
        var bytes = new byte[byteLength];
        action(bytes, state);
        if (!Utf8.IsValid(bytes))
        {
            throw new ArgumentException("The bytes written are not valid UTF-8.", nameof(action));
        }
        return new(bytes);
    }

    /// <summary>Returns the UTF-8 byte length (not the scalar count).</summary>
    public int ByteLength
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _bytes is { } b ? b.Length : 0;
    }

    public bool IsEmpty
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _bytes is null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> AsSpan() => _bytes;

    /// <summary>Returns a span of the bytes between <paramref name="start"/> and <paramref name="end"/>.</summary>
    public ReadOnlySpan<byte> AsSpan(StringCursor start, StringCursor end)
    {
        CheckSpan(start, end, "AsSpan");
        return new(_bytes, start.Offset, end.Offset - start.Offset);
    }

    /// <summary>Returns the underlying UTF-8 bytes as read-only memory.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlyMemory<byte> AsMemory() => _bytes;

    /// <summary>Returns the array and byte length of this string for cursor loops.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal StringBounds GetBounds() => _bytes is { } b ? new(b, b.Length) : default;

    internal byte[]? Bytes
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _bytes;
    }

    internal int Start => 0;

    internal int End
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ByteLength;
    }

    /// <summary>Returns a cursor at byte offset <paramref name="index"/> (must be on a scalar boundary).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal StringCursor CursorAt(int index) => new(index);

    /// <summary>Returns the byte at <paramref name="index"/>.</summary>
    public byte ByteAt(int index) => AsSpan()[index];

    /// <summary>Counts the Unicode scalars in O(n) using SIMD.</summary>
    public int Count() => Utf8Ops.CountScalars(AsSpan());

    public bool IsAscii() => Ascii.IsValid(AsSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RuneEnumerator EnumerateRunes() => new(_bytes);

    /// <summary>Always true because a <see cref="Utf8String"/> always owns its full array.</summary>
    public bool IsCompact => true;

    /// <summary>Returns this string unchanged because strings no longer share slices of larger arrays.</summary>
    public Utf8String Copy() => this;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(Utf8String other)
    {
        byte[]? a = _bytes, b = other._bytes;
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Length != b.Length) return false;
        if (a.Length == 0) return true;
        if (MemoryMarshal.GetArrayDataReference(a) != MemoryMarshal.GetArrayDataReference(b)) return false;
        return a.Length == 1 || ((ReadOnlySpan<byte>)a).SequenceEqual(b);
    }

    /// <summary>Checks whether this string equals raw UTF-8 bytes without allocating.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContentEquals(ReadOnlySpan<byte> utf8) => ((ReadOnlySpan<byte>)_bytes).SequenceEqual(utf8);

    public override bool Equals(object? obj) => obj is Utf8String s && Equals(s);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override int GetHashCode() => Utf8Ops.Hash(_bytes);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int CompareTo(Utf8String other)
    {
        byte[]? a = _bytes, b = other._bytes;
        if (a is not null && b is not null)
        {
            int d = MemoryMarshal.GetArrayDataReference(a) - MemoryMarshal.GetArrayDataReference(b);
            if (d != 0) return d;
        }
        return ((ReadOnlySpan<byte>)a).SequenceCompareTo(b);
    }

    int IComparable.CompareTo(object? obj) => obj switch
    {
        null => 1,
        Utf8String s => CompareTo(s),
        _ => throw new ArgumentException("Not a Utf8String.", nameof(obj)),
    };

    public static bool operator ==(Utf8String a, Utf8String b) => a.Equals(b);
    public static bool operator !=(Utf8String a, Utf8String b) => !a.Equals(b);
    public static bool operator <(Utf8String a, Utf8String b) => a.CompareTo(b) < 0;
    public static bool operator >(Utf8String a, Utf8String b) => a.CompareTo(b) > 0;
    public static bool operator <=(Utf8String a, Utf8String b) => a.CompareTo(b) <= 0;
    public static bool operator >=(Utf8String a, Utf8String b) => a.CompareTo(b) >= 0;

    /// <summary>Decodes this string into a .NET UTF-16 <see cref="string"/>.</summary>
    public override string ToString() => _bytes is null ? "" : Encoding.UTF8.GetString(_bytes);

    /// <summary>Validates that both cursors are in bounds, ordered, and on scalar boundaries.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CheckSpan(StringCursor start, StringCursor end, string op)
    {
        if (start.Offset > end.Offset)
        {
            throw new ArgumentException($"{op}: the start cursor is after the end cursor.", nameof(start));
        }
        int len = ByteLength;
        if (start.Offset < 0 || end.Offset > len)
        {
            throw new ArgumentOutOfRangeException(nameof(start), $"{op}: the cursors are outside the string.");
        }
        ReadOnlySpan<byte> b = _bytes;
        if (!Cursors.IsBoundary(b, start.Offset) || !Cursors.IsBoundary(b, end.Offset))
        {
            Cursors.ThrowNotBoundary(op);
        }
    }
}
