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

using System.Collections;
using System.Runtime.CompilerServices;
using System.Text;

namespace BjoString;

/// <summary>Enumerates the Unicode scalars of a <see cref="Utf8String"/> in place.</summary>
[NonUserCode]
public struct RuneEnumerator : IEnumerator<Rune>, IEnumerable<Rune>
{
    private readonly byte[]? _bytes;
    private readonly int _end;
    private int _next;
    private Rune _current;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal RuneEnumerator(byte[]? bytes)
        : this(bytes, 0, bytes is null ? 0 : bytes.Length)
    {
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal RuneEnumerator(byte[]? bytes, int start, int end)
    {
        _bytes = bytes;
        _next = start;
        _end = end;
        _current = default;
    }

    public readonly Rune Current
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _current;
    }

    readonly object IEnumerator.Current => _current;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        int i = _next;
        if (i >= _end) return false;
        (_current, _next) = Cursors.RefNextUnchecked(_bytes!, i);
        return true;
    }

    public readonly RuneEnumerator GetEnumerator() => this;

    readonly IEnumerator<Rune> IEnumerable<Rune>.GetEnumerator() => this;

    readonly IEnumerator IEnumerable.GetEnumerator() => this;

    void IEnumerator.Reset() => throw new NotSupportedException();

    readonly void IDisposable.Dispose() { }
}

/// <summary>
/// Enumerates fields separated by a delimiter without allocating during <see cref="MoveNext"/>.
/// Read <see cref="CurrentSpan"/> for zero-copy access or <see cref="Current"/> for an independent <see cref="Utf8String"/>.
/// </summary>
[NonUserCode]
public struct SplitEnumerator : IEnumerator<Utf8String>, IEnumerable<Utf8String>
{
    private readonly Utf8String _source;
    private readonly byte[]? _bytes;
    private readonly byte[]? _sepBytes;
    private readonly int _sepLen;
    private readonly int _end;
    private int _next;
    private int _start;
    private int _len;
    private bool _done;

    internal SplitEnumerator(Utf8String s, Utf8String separator)
    {
        _source = s;
        _bytes = s.Bytes;
        _sepBytes = separator.Bytes;
        _sepLen = _sepBytes is null ? 0 : _sepBytes.Length;
        _next = 0;
        _end = _bytes is null ? 0 : _bytes.Length;
        _start = 0;
        _len = 0;
        _done = false;
    }

    /// <summary>Returns the current field as a zero-copy UTF-8 span.</summary>
    public readonly ReadOnlySpan<byte> CurrentSpan
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(_bytes, _start, _len);
    }

    /// <summary>Returns the current field as a zero-copy <see cref="Utf8Slice"/>.</summary>
    public readonly Utf8Slice CurrentSlice
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(_bytes, _start, _start + _len);
    }

    /// <summary>Returns the current field as an independent <see cref="Utf8String"/> (allocating lazily).</summary>
    public readonly Utf8String Current
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _source.CopyOf(_start, _start + _len);
    }

    readonly object IEnumerator.Current => Current;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        if (_done) return false;
        int k;
        if (_sepLen == 0)
        {
            k = -1;
        }
        else
        {
            var rest = new ReadOnlySpan<byte>(_bytes, _next, _end - _next);
            k = _sepLen == 1
                ? rest.IndexOf(_sepBytes![0])
                : rest.IndexOf(_sepBytes);
        }
        _start = _next;
        if (k < 0)
        {
            _len = _end - _next;
            _done = true;
            return true;
        }
        _len = k;
        _next += k + _sepLen;
        return true;
    }

    public readonly SplitEnumerator GetEnumerator() => this;

    readonly IEnumerator<Utf8String> IEnumerable<Utf8String>.GetEnumerator() => this;

    readonly IEnumerator IEnumerable.GetEnumerator() => this;

    void IEnumerator.Reset() => throw new NotSupportedException();

    readonly void IDisposable.Dispose() { }
}
