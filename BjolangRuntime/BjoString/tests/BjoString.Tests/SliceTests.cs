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

using System.Text;
using System.Text.Unicode;
using static BjoString.Tests.Gen;

namespace BjoString.Tests;

public static class SliceTests
{
    /// <summary>Returns true if offset i is at the end or on a UTF-8 scalar boundary.</summary>
    private static bool OnBoundary(byte[] bytes, int i) => i == bytes.Length || (bytes[i] & 0xC0) != 0x80;

    /// <summary>
    /// Verifies SubstringBytes accepts every UTF-8 scalar boundary range and rejects mid-scalar or out-of-range offsets.
    /// </summary>
    [Test]
    public static void SubstringBytesOnlyOnBoundaries()
    {
        var s = U("aé😀b");
        var bytes = s.AsSpan().ToArray();
        for (int start = 0; start <= bytes.Length; start++)
        {
            for (int end = start; end <= bytes.Length; end++)
            {
                bool onBoundaries = OnBoundary(bytes, start) && OnBoundary(bytes, end);
                string what = $"[{start}, {end}) of {s}";
                if (onBoundaries)
                {
                    var sub = s.SubstringBytes(start, end - start);
                    Check.SequenceEqual(bytes[start..end], sub.AsSpan().ToArray(), what);
                    Check.True(Utf8.IsValid(sub.AsSpan()), $"valid {what}");
                    Check.Equal(Encoding.UTF8.GetString(bytes[start..end]), sub.ToString(), $"text {what}");
                    if (start == 0 && end == bytes.Length)
                        Check.True(ReferenceEquals(s.Bytes, sub.Bytes), "whole range returns self");
                    else if (start == end)
                        Check.True(sub.Bytes is null && sub.IsEmpty, "empty range is null-backed");
                    else
                        Check.True(!ReferenceEquals(s.Bytes, sub.Bytes), "proper substring copies");
                }
                else
                {
                    int st = start, en = end;
                    Check.Throws<ArgumentException>(() => s.SubstringBytes(st, en - st), $"rejected {what}");
                }
            }
        }
        int n = bytes.Length;
        Check.Throws<ArgumentOutOfRangeException>(() => s.SubstringBytes(-1, 1), "before start");
        Check.Throws<ArgumentOutOfRangeException>(() => s.SubstringBytes(n + 1, 0), "after end");
        Check.Throws<ArgumentOutOfRangeException>(() => s.SubstringBytes(0, n + 1), "longer than string");
        Check.Throws<ArgumentOutOfRangeException>(() => s.SubstringBytes(1, -1), "negative length");
        Check.True(s.SubstringBytes(0, 0).IsEmpty, "empty substring");
    }

    /// <summary>Verifies all empty string constructors normalize backing bytes to null.</summary>
    [Test]
    public static void EmptyStringsAreNullBacked()
    {
        var nonEmpty = U("abc");
        var start = StringCursor.Start(nonEmpty);
        Check.True(Utf8String.TryFromUtf8([], out var tryEmpty), "TryFromUtf8 empty");

        var empties = new (string Name, Utf8String Value)[]
        {
            ("default", default),
            ("Empty", Utf8String.Empty),
            ("FromUtf16", Utf8String.FromUtf16("")),
            ("FromUtf8", Utf8String.FromUtf8([])),
            ("TryFromUtf8", tryEmpty),
            ("FromUtf8Lossy", Utf8String.FromUtf8Lossy([])),
            ("Create", Utf8String.Create(0, 0, static (_, _) => { })),
            ("Substring", nonEmpty.Substring(start, start)),
            ("SubstringBytes", nonEmpty.SubstringBytes(0, 0)),
            ("Trim", U("   ").Trim()),
            ("Concat", Utf8String.Concat(Utf8String.Empty, Utf8String.Empty)),
        };

        foreach (var (name, value) in empties)
        {
            Check.True(value.IsEmpty, $"{name} IsEmpty");
            Check.True(value.Bytes is null, $"{name} Bytes is null");
            Check.Equal(0, value.ByteLength, $"{name} ByteLength");
            Check.True(value == Utf8String.Empty, $"{name} equals Empty");
        }
    }

    [Test]
    public static void SubstringsAreIndependent()
    {
        var u = U("  ab,cé,😀  ");
        var t = u.Trim();
        Check.Equal("ab,cé,😀", t.ToString(), "trimmed");
        Check.True(!ReferenceEquals(u.Bytes, t.Bytes) && t.IsCompact, "trim copies");
        var cut = StringCursor.Next(u, StringCursor.Next(u, StringCursor.Start(u)));
        var sub = u.Substring(cut, StringCursor.End(u));
        Check.True(!ReferenceEquals(u.Bytes, sub.Bytes) && sub.IsCompact, "substring copies");
        Check.Equal(new StringCursor(0), StringCursor.Start(sub), "substring cursor starts at 0");
        Check.True(t.Split(U(",")).All(f => f.IsCompact && !ReferenceEquals(t.Bytes, f.Bytes)), "split copies");
        Check.True(u.IsCompact && ReferenceEquals(u.Bytes, u.Copy().Bytes), "Copy returns self");
        Check.True(default(Utf8String).IsCompact && default(Utf8String).Copy().IsEmpty, "empty Copy");
    }

    [Test]
    public static void SplitEnumeratorSpanAndLazyCurrent()
    {
        var t = U("ab,cé,😀,");
        var spans = new List<string>();
        var strings = new List<Utf8String>();
        var e = t.EnumerateSplit(U(","));
        while (e.MoveNext())
        {
            spans.Add(Encoding.UTF8.GetString(e.CurrentSpan));
            strings.Add(e.Current);
        }
        Check.SequenceEqual(["ab", "cé", "😀", ""], spans, "CurrentSpan fields");
        Check.SequenceEqual(["ab", "cé", "😀", ""], strings.Select(s => s.ToString()), "Current fields");
        Check.True(strings[3].Bytes is null, "trailing empty field is null-backed");
        Check.True(strings.Take(3).All(s => !ReferenceEquals(t.Bytes, s.Bytes)), "Current copies");

        // Single-field split returns the original string without copying.
        var single = U("whole");
        var e2 = single.EnumerateSplit(U(","));
        Check.True(e2.MoveNext(), "single field exists");
        Check.SequenceEqual("whole"u8.ToArray(), e2.CurrentSpan.ToArray(), "single CurrentSpan");
        Check.True(ReferenceEquals(single.Bytes, e2.Current.Bytes), "single Current returns self");
        Check.True(!e2.MoveNext(), "single field ends");
    }

    [Test]
    public static void UnchangedIsItself()
    {
        var s = U("ABC");
        Check.True(ReferenceEquals(s.Bytes, s.Replace(U("x"), U("y")).Bytes), "replace");
        Check.True(ReferenceEquals(s.Bytes, s.ToUpperInvariant().Bytes), "upper");
        Check.True(ReferenceEquals(s.Bytes, s.Trim().Bytes), "trim");
        Check.True(ReferenceEquals(s.Bytes, s.Split(U(",")).Single().Bytes), "split");
        Check.True(ReferenceEquals(s.Bytes, Utf8String.Concat(U(""), s, U("")).Bytes), "concat of one");
        Check.True(ReferenceEquals(s.Bytes, s.Substring(StringCursor.Start(s), StringCursor.End(s)).Bytes), "whole substring");
        Check.True(ReferenceEquals(s.Bytes, s.SubstringBytes(0, s.ByteLength).Bytes), "whole SubstringBytes");
    }

    /// <summary>
    /// Verifies StringBounds cursor operations match Utf8String cursor operations at every offset.
    /// </summary>
    [Test]
    public static void BoundsStepsAreTheStringSteps()
    {
        var u = U("ab,cé,😀€z");
        foreach (var (what, s) in new[] { ("whole", u), ("empty", default(Utf8String)) })
        {
            var b = StringBounds.Of(s);
            for (int i = -1; i <= u.ByteLength + 1; i++)
            {
                var c = new StringCursor(i);
                string at = $"{what} at {i}";
                Check.Equal(StringCursor.AtEnd(s, c), StringCursor.AtEnd(b, c), $"end?, {at}");
                Check.Equal(Outcome(() => StringCursor.Ref(s, c)), Outcome(() => StringCursor.Ref(b, c)), $"ref, {at}");
                Check.Equal(Outcome(() => StringCursor.Next(s, c)), Outcome(() => StringCursor.Next(b, c)), $"next, {at}");
                Check.Equal(Outcome(() => StringCursor.Prev(s, c)), Outcome(() => StringCursor.Prev(b, c)), $"prev, {at}");
                Check.Equal(Outcome(() => StringCursor.RefNext(s, c)), Outcome(() => StringCursor.RefNext(b, c)), $"ref+next, {at}");
            }
        }

        static string Outcome<T>(Func<T> f)
        {
            try
            {
                return $"{f()}";
            }
            catch (Exception e)
            {
                return $"{e.GetType().Name}: {e.Message}";
            }
        }
    }

    [Test]
    public static void ConcatAndJoin()
    {
        var rng = new Random(32);
        for (int i = 0; i < Cases / 5; i++)
        {
            var mids = Enumerable.Range(0, rng.Next(5)).Select(_ => Text(rng, 3)).ToArray();
            var subs = mids.Select(U).ToArray();
            Check.Equal(string.Concat(mids), Utf8String.Concat(subs).ToString(), "concat");
            Check.Equal(string.Join(",", mids), Utf8String.Join(U(","), subs).ToString(), "join");
            Check.Equal(string.Join(",", mids), Utf8String.Join(U(","), (IEnumerable<Utf8String>)subs).ToString(), "join enumerable");
        }
        var t = U("a, b, c");
        Check.Equal("a;b;c", Utf8String.Join(U(";"), t.EnumerateSplit(U(", "))).ToString(), "join split fields");
    }

    [Test]
    public static void BoxedEquality()
    {
        object a = U("ord"), b = U("ord"), other = U("orc");
        Check.True(a.Equals(b) && b.Equals(a), "both ways");
        Check.Equal(a.GetHashCode(), b.GetHashCode(), "hash");
        Check.True(!a.Equals(other) && !other.Equals(a), "different text");
        Check.True(!a.Equals("ord"), "not a .NET string");
    }

    [Test]
    public static void LookupBySpan()
    {
        var map = new Dictionary<Utf8String, int> { [U("key")] = 1, [U("ключ")] = 2 };
        var text = U("a key, a ключ");
        var key = text.Substring(text.IndexOf(U("key"))!.Value, text.IndexOf(U(","))!.Value);
        Check.True(map.TryGetValue(key, out int v) && v == 1, "substring finds its text");
        var bySpan = new Dictionary<Utf8String, int>(map, Utf8StringComparer.Ordinal).GetAlternateLookup<ReadOnlySpan<byte>>();
        Check.True(bySpan.TryGetValue("ключ"u8, out v) && v == 2, "by span");
        Check.True(!bySpan.ContainsKey("nope"u8), "missing");
    }
}
