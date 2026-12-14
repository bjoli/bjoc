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

public static class Utf8SliceTests
{
    private static bool OnBoundary(byte[] bytes, int i) => i == bytes.Length || (bytes[i] & 0xC0) != 0x80;

    private static Utf8Slice Middle(string pre, string mid, string post)
    {
        var u = U(pre + mid + post);
        int start = ByteOffset(pre + mid, pre.Length);
        int end = ByteOffset(pre + mid, pre.Length + mid.Length);
        return Utf8Slice.FromString(u, new StringCursor(start), new StringCursor(end));
    }

    [Test]
    public static void FromBytesAndSubBytesEnforceUtf8Boundaries()
    {
        var s = U("aé😀b");
        var bytes = s.AsSpan().ToArray();
        for (int start = 0; start <= bytes.Length; start++)
        {
            for (int end = start; end <= bytes.Length; end++)
            {
                bool onBoundaries = OnBoundary(bytes, start) && OnBoundary(bytes, end);
                string what = $"[{start}, {end})";
                if (onBoundaries)
                {
                    var sl = Utf8Slice.FromBytes(s, start, end - start);
                    Check.SequenceEqual(bytes[start..end], sl.AsSpan().ToArray(), what);
                    Check.True(Utf8.IsValid(sl.AsSpan()), $"valid {what}");
                    Check.Equal(Encoding.UTF8.GetString(bytes[start..end]), sl.ToString(), $"text {what}");
                    Check.Equal(new StringCursor(start), sl.Start, $"start cursor {what}");
                    Check.Equal(new StringCursor(end), sl.End, $"end cursor {what}");
                    if (start == end)
                    {
                        Check.True(sl.IsEmpty && sl.Bytes is null, $"empty releases array {what}");
                    }
                    else
                    {
                        Check.True(ReferenceEquals(s.Bytes, sl.Bytes), $"non-empty shares array {what}");
                    }
                }
                else
                {
                    int st = start, en = end;
                    Check.Throws<ArgumentException>(() => Utf8Slice.FromBytes(s, st, en - st), $"rejected {what}");
                }
            }
        }

        // SubBytes on a non-zero-start slice checks boundaries relative to the slice.
        var mid = Middle("😀", "aé😀b", "é");
        for (int start = 0; start <= bytes.Length; start++)
        {
            for (int end = start; end <= bytes.Length; end++)
            {
                bool onBoundaries = OnBoundary(bytes, start) && OnBoundary(bytes, end);
                if (onBoundaries)
                {
                    var sub = mid.SubBytes(start, end - start);
                    Check.SequenceEqual(bytes[start..end], sub.AsSpan().ToArray(), $"SubBytes [{start}, {end})");
                }
                else
                {
                    int st = start, en = end;
                    Check.Throws<ArgumentException>(() => mid.SubBytes(st, en - st), $"SubBytes rejected [{st}, {en})");
                }
            }
        }

        int n = bytes.Length;
        Check.Throws<ArgumentOutOfRangeException>(() => Utf8Slice.FromBytes(s, -1, 1), "negative start");
        Check.Throws<ArgumentOutOfRangeException>(() => Utf8Slice.FromBytes(s, 0, -1), "negative len");
        Check.Throws<ArgumentOutOfRangeException>(() => Utf8Slice.FromBytes(s, n + 1, 0), "past end");
        Check.Throws<ArgumentOutOfRangeException>(() => Utf8Slice.FromBytes(s, 0, n + 1), "len past end");
        Check.Throws<ArgumentOutOfRangeException>(() => Utf8Slice.FromBytes(s, int.MaxValue, 1), "overflow");
        Check.Throws<ArgumentOutOfRangeException>(() => mid.SubBytes(-1, 1), "SubBytes negative start");
        Check.Throws<ArgumentOutOfRangeException>(() => mid.SubBytes(0, n + 1), "SubBytes past end");
    }

    [Test]
    public static void CursorsAreSourceRelativeAndChecked()
    {
        var u = U("  ab,cé,😀  ");
        var sl = Utf8Slice.FromString(u).Trim();
        Check.Equal("ab,cé,😀", sl.ToString(), "trimmed");
        Check.Equal(new StringCursor(2), sl.Start, "source-relative start");

        // Walk forward and backward using source-relative cursors.
        var forward = new List<Rune>();
        for (var c = sl.Start; !sl.AtEnd(c);)
        {
            Check.Equal(sl.Ref(c), StringCursor.Ref(u, c), "slice cursor reads source");
            var (r, next) = sl.RefNext(c);
            Check.Equal(r, sl.Ref(c), "RefNext rune");
            Check.Equal(next, sl.Next(c), "RefNext cursor");
            forward.Add(r);
            c = next;
        }
        Check.SequenceEqual("ab,cé,😀".EnumerateRunes(), forward, "forward walk");
        Check.SequenceEqual("ab,cé,😀".EnumerateRunes(), sl.EnumerateRunes(), "EnumerateRunes");

        var backward = new List<Rune>();
        for (var c = sl.End; c > sl.Start;)
        {
            c = sl.Prev(c);
            backward.Add(sl.Ref(c));
        }
        backward.Reverse();
        Check.SequenceEqual("ab,cé,😀".EnumerateRunes(), backward, "backward walk");

        // Out-of-bounds cursors throw.
        Check.Throws<ArgumentOutOfRangeException>(() => sl.Ref(StringCursor.Start(u)), "before slice start");
        Check.Throws<ArgumentOutOfRangeException>(() => sl.Next(StringCursor.Start(u)), "next before start");
        Check.Throws<ArgumentOutOfRangeException>(() => sl.Ref(sl.End), "ref at slice end");
        Check.Throws<ArgumentOutOfRangeException>(() => sl.Prev(sl.Start), "prev at slice start");
        Check.Throws<ArgumentOutOfRangeException>(() => sl.Sub(StringCursor.Start(u), sl.End), "Sub before start");

        // Search returns a cursor valid in both the slice and the backing string.
        var atE = sl.IndexOf(U("é"))!.Value;
        Check.Equal(new Rune('é'), StringCursor.Ref(u, atE), "IndexOf cursor valid in source");
        Check.Equal(new Rune('é'), sl.Ref(atE), "IndexOf cursor valid in slice");
        Check.Equal("ab,c", sl.Sub(sl.Start, atE).ToString(), "Sub with search cursor");
        Check.Equal(atE, sl.IndexOfAny(U("é😀"), sl.Start), "IndexOfAny string");
        Check.Equal(atE, sl.IndexOfAny(Utf8Slice.FromString(U("é😀")), sl.Start), "IndexOfAny slice");
    }

    [Test]
    public static void ToUtf8StringAndEqualityMatchString()
    {
        var whole = U("héllo 😀");
        var slWhole = Utf8Slice.FromString(whole);
        Check.True(ReferenceEquals(whole.Bytes, slWhole.ToUtf8String().Bytes), "whole slice avoids copy");

        var mid = Middle("pre", "héllo", "post");
        var materialized = mid.ToUtf8String();
        Check.Equal("héllo", materialized.ToString(), "materialized text");
        Check.True(!ReferenceEquals(mid.Bytes, materialized.Bytes), "proper slice copies");
        Check.True(mid.Equals(U("héllo")), "Equals Utf8String");
        Check.Equal(U("héllo").GetHashCode(), mid.GetHashCode(), "hash matches Utf8String");
        Check.Equal(0, mid.CompareTo(U("héllo")), "CompareTo matches");
        Check.True(mid < Middle("x", "héllp", "y"), "ordering");

        var sb = new Utf8StringBuilder();
        sb.Append(U("[")).Append(mid).Append(U("]"));
        Check.Equal("[héllo]", sb.ToUtf8String().ToString(), "builder append slice");

        var num = Middle("x=", "-42", ";");
        Check.Equal(-42, Utf8Number.ParseInt(num), "ParseInt");
        Check.Equal(-42L, Utf8Number.ParseLong(num), "ParseLong");
        var dbl = Middle("v=", "3.5", "!");
        Check.True(Utf8Number.TryParseDouble(dbl, out double dv) && dv == 3.5, "TryParseDouble");
    }

    [Test]
    public static void SplitAndLineCursorsMatchReference()
    {
        var cases = new[] { "", "a", "a,b,c", ",a,,b,", "é,😀,z" };
        var sep = U(",");
        foreach (var text in cases)
        {
            var sl = Middle("<<", text, ">>");
            var fields = new List<string>();
            for (var c = SplitSliceCursor.Start(sl, sep); !c.IsDone; c = c.Advance(sl, sep))
            {
                fields.Add(c.Current(sl).ToString());
            }
            Check.SequenceEqual(text.Split(','), fields, $"SplitSliceCursor \"{text}\"");
        }

        // Empty separator yields the whole slice once.
        var one = Middle("x", "abc", "y");
        var single = new List<string>();
        for (var c = SplitSliceCursor.Start(one, U("")); !c.IsDone; c = c.Advance(one, U("")))
        {
            single.Add(c.Current(one).ToString());
        }
        Check.SequenceEqual(["abc"], single, "empty sep");

        // TrySplitOnce
        var kv = Middle("  ", "key: val: 2", "  ");
        Check.True(kv.TrySplitOnce(U(": "), out var k, out var v), "TrySplitOnce found");
        Check.Equal("key", k.ToString(), "TrySplitOnce before");
        Check.Equal("val: 2", v.ToString(), "TrySplitOnce after");
        Check.True(!kv.TrySplitOnce(U("="), out _, out _), "TrySplitOnce missing");

        // LineSliceCursor
        var lineCases = new (string Input, string[] Expected)[]
        {
            ("", []),
            ("a", ["a"]),
            ("a\n", ["a"]),
            ("a\r\n", ["a"]),
            ("\n", [""]),
            ("\r\n", [""]),
            ("a\nb\n", ["a", "b"]),
            ("a\r\nb\r\nc", ["a", "b", "c"]),
            ("a\n\nb", ["a", "", "b"]),
            ("åäö\r\n😀\n", ["åäö", "😀"]),
        };
        foreach (var (input, expected) in lineCases)
        {
            var sl = Middle("xx", input, "yy");
            var lines = new List<string>();
            for (var c = LineSliceCursor.Start(sl); !c.IsDone; c = c.Advance(sl))
            {
                lines.Add(c.Current(sl).ToString());
            }
            Check.SequenceEqual(expected, lines, $"LineSliceCursor \"{input.Replace("\r", "\\r").Replace("\n", "\\n")}\"");
        }
    }

    [Test]
    public static void MismatchedIteratorCursorsAreRejected()
    {
        var big = Utf8Slice.FromString(U(new string('a', 4000) + "\nrest"));
        var small = Utf8Slice.FromString(U("é"));

        // Pairing a cursor from a large slice with a shorter slice must throw, never read OOB.
        var lineCursor = LineSliceCursor.Start(big);
        Check.Throws<ArgumentOutOfRangeException>(() => lineCursor.Current(small), "line Current OOB");
        Check.Throws<ArgumentOutOfRangeException>(() => lineCursor.Advance(small), "line Advance OOB");

        var splitCursor = SplitSliceCursor.Start(big, U("\n"));
        Check.Throws<ArgumentOutOfRangeException>(() => splitCursor.Current(small), "split Current OOB");
        Check.Throws<ArgumentOutOfRangeException>(() => splitCursor.Advance(small, U("\n")), "split Advance OOB");

        // Pairing a cursor at byte offset 1 (mid-scalar of "é") must reject invalid UTF-8 boundaries.
        var ascii = Utf8Slice.FromString(U("a\nb"));
        var midChar = LineSliceCursor.Start(ascii);
        Check.Throws<ArgumentException>(() => midChar.Current(small), "line Current mid-scalar");
        var midSplit = SplitSliceCursor.Start(ascii, U("\n"));
        Check.Throws<ArgumentException>(() => midSplit.Current(small), "split Current mid-scalar");
        var midAdvance = SplitSliceCursor.Start(Utf8Slice.FromString(U("a,b")), U(","));
        Check.Throws<ArgumentException>(() => midAdvance.Current(small), "split Current mid-scalar end");

        // Calling Current on a finished cursor throws.
        var doneLine = LineSliceCursor.Start(Utf8Slice.Empty);
        Check.Throws<ArgumentOutOfRangeException>(() => doneLine.Current(small), "done line Current");
    }
}
