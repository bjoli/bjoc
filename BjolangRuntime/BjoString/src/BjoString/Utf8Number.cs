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

using System.Buffers.Text;
using System.Globalization;

namespace BjoString;

/// <summary>
/// Numbers to and from UTF-8 text in the invariant culture, with the same
/// styles as Bjolang's <c>BjoNum</c>, and without a UTF-16 string between.
/// </summary>
[NonUserCode]
public static class Utf8Number
{
    public static Utf8String Format(int n) => Format<int>(n);

    public static Utf8String Format(long n) => Format<long>(n);

    public static Utf8String Format(byte n) => Format<byte>(n);

    /// <summary>The shortest text that reads back as the same double.</summary>
    public static Utf8String Format(double d) => Format<double>(d);

    private static Utf8String Format<T>(T value) where T : IUtf8SpanFormattable
    {
        Span<byte> buffer = stackalloc byte[64];
        if (!value.TryFormat(buffer, out int written, default, CultureInfo.InvariantCulture))
        {
            throw new InvalidOperationException("A number did not fit in 64 bytes.");
        }
        return new(buffer[..written].ToArray());
    }

    public static int ParseInt(ReadOnlySpan<byte> utf8) =>
        int.Parse(utf8, NumberStyles.Integer, CultureInfo.InvariantCulture);

    /// <summary>A sign and digits only; overflows rather than saturating.</summary>
    public static long ParseLong(ReadOnlySpan<byte> utf8) =>
        long.Parse(utf8, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

    /// <summary>
    /// As <c>double.Parse</c> with <c>NumberStyles.Float</c>. <c>FastDouble</c>
    /// is tried first, then <c>Utf8Parser</c>, because both are faster, and an
    /// answer of either is taken only when it read all of the text. Text
    /// neither is sure of, such as text with white space around it, goes to
    /// <c>double.Parse</c>, so the value and the exception are the same as
    /// before.
    /// </summary>
    public static double ParseDouble(ReadOnlySpan<byte> utf8)
    {
        if (FastDouble.TryParse(utf8, out double fast)) return fast;

        return Utf8Parser.TryParse(utf8, out double value, out int used) && used == utf8.Length
            ? value
            : double.Parse(utf8, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// As <see cref="ParseDouble(ReadOnlySpan{byte})"/>, with the same fast
    /// paths. Returns false, with no exception, for text that
    /// <c>double.Parse</c> rejects.
    /// </summary>
    public static bool TryParseDouble(ReadOnlySpan<byte> utf8, out double value)
    {
        if (FastDouble.TryParse(utf8, out value)) return true;

        if (Utf8Parser.TryParse(utf8, out value, out int used) && used == utf8.Length) return true;

        return double.TryParse(utf8, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    public static bool TryParseDouble(Utf8String s, out double value) => TryParseDouble(s.AsSpan(), out value);

    public static bool TryParseDouble(Utf8Slice s, out double value) => TryParseDouble(s.AsSpan(), out value);

    public static int ParseInt(Utf8String s) => ParseInt(s.AsSpan());

    public static int ParseInt(Utf8Slice s) => ParseInt(s.AsSpan());

    public static long ParseLong(Utf8String s) => ParseLong(s.AsSpan());

    public static long ParseLong(Utf8Slice s) => ParseLong(s.AsSpan());

    public static double ParseDouble(Utf8String s) => ParseDouble(s.AsSpan());

    public static double ParseDouble(Utf8Slice s) => ParseDouble(s.AsSpan());
}
