using System;
using System.Collections.Generic;
using Xunit;
using SchemeList;
using static SchemeList.SchemeList;

namespace SchemeList.Tests;

public class SchemeListTests
{
    [Fact]
    public void TestPrimitives_Cons_Car_Cdr_IsEmpty()
    {
        var empty = SchemeList<int>.Empty;
        Assert.True(empty.IsEmpty);
        Assert.True(IsEmpty(empty));

        var list1 = Cons(10, empty);
        Assert.False(list1.IsEmpty);
        Assert.Equal(10, list1.Car);
        Assert.Equal(10, list1.Head);
        Assert.Equal(10, Car(list1));
        Assert.Same(empty, list1.Cdr);
        Assert.Same(empty, list1.Tail);
        Assert.Same(empty, Cdr(list1));
    }

    [Fact]
    public void TestEmptyList_ThrowsOnCarAndCdr()
    {
        var empty = Empty<string>();
        Assert.Throws<InvalidOperationException>(() => empty.Car);
        Assert.Throws<InvalidOperationException>(() => empty.Cdr);
        Assert.Throws<InvalidOperationException>(() => Car(empty));
        Assert.Throws<InvalidOperationException>(() => Cdr(empty));
    }

    [Fact]
    public void TestAllEmptyListsAreEqual()
    {
        var empty1 = SchemeList<int>.Empty;
        var empty2 = Nil<int>.Instance;
        var empty3 = new Nil<int>();

        Assert.Equal(empty1, empty2);
        Assert.Equal(empty2, empty3);
        Assert.Equal(empty1, empty3);
        Assert.True(empty1 == empty3);
        Assert.True(empty1.Equals(empty3));
        Assert.True(empty3.Equals((object)empty1));

        // Cons with different instances of empty list
        var cons1 = Cons(42, empty1);
        var cons2 = Cons(42, empty3);
        Assert.Equal(cons1, cons2);
        Assert.True(cons1 == cons2);
    }

    [Fact]
    public void TestForeachLoop_Enumerator()
    {
        SchemeList<string> list = ["apple", "banana", "cherry"];
        var collected = new List<string>();

        foreach (var item in list)
        {
            collected.Add(item);
        }

        Assert.Equal(new[] { "apple", "banana", "cherry" }, collected);
    }

    [Fact]
    public void TestPatternMatching_ConsDeconstruct()
    {
        SchemeList<int> list = [1, 2, 3];

        if (list is Cons<int>(var head, var tail))
        {
            Assert.Equal(1, head);
            Assert.Equal(2, tail!.Car);
        }
        else
        {
            Assert.Fail("Pattern match failed for Cons");
        }

        // Switch expression with Cons and Nil
        string description = list switch
        {
            Cons<int>(var h, var t) => $"Head: {h}, Tail Count: {t!.Length}",
            Nil<int> => "Empty",
            _ => "Unknown"
        };

        Assert.Equal("Head: 1, Tail Count: 2", description);
    }

    [Fact]
    public void TestPatternMatching_ThreeTupleDeconstruct()
    {
        SchemeList<int> empty = Empty<int>();
        SchemeList<int> cons = Cons(42, empty);

        empty.DeconstructState(out bool isEmp1, out int car1, out _);
        Assert.True(isEmp1);

        cons.DeconstructState(out bool isEmp2, out int car2, out _);
        Assert.False(isEmp2);
        Assert.Equal(42, car2);
    }

    [Fact]
    public void TestMultiElementDeconstruct()
    {
        SchemeList<int> list = [10, 20, 30, 40, 50];

        // 2 head elements + tail
        var (c1, c2, tail2) = list;
        Assert.Equal(10, c1);
        Assert.Equal(20, c2);
        Assert.Equal(SchemeList.Create([30, 40, 50]), tail2);

        // 3 head elements + tail
        var (x1, x2, x3, tail3) = list;
        Assert.Equal(10, x1);
        Assert.Equal(20, x2);
        Assert.Equal(30, x3);
        Assert.Equal(SchemeList.Create([40, 50]), tail3);

        // Pattern matching in switch expression with multi-element deconstruct
        string result = list switch
        {
            (10, 20, 30, var rest) => $"Matched first 3 elements, rest length = {rest!.Length}",
            _ => "No match"
        };
        Assert.Equal("Matched first 3 elements, rest length = 2", result);
    }

    [Fact]
    public void TestCSharpListPatterns_ExactAndRest()
    {
        SchemeList<int> empty = Empty<int>();
        SchemeList<int> one = [10];
        SchemeList<int> two = [10, 20];
        SchemeList<int> three = [10, 20, 30];

        // Match exact number of elements using C# List Patterns []
        Assert.Equal("Empty", MatchList(empty));
        Assert.Equal("Exactly 1 item: 10", MatchList(one));
        Assert.Equal("Exactly 2 items: 10, 20", MatchList(two));
        Assert.Equal("3 or more items: 10, 20", MatchList(three));

        // A rest pattern without a subpattern needs no Slice method.
        static string MatchList(SchemeList<int> l) => l switch
        {
            [] => "Empty",
            [var a] => $"Exactly 1 item: {a}",
            [var a, var b] => $"Exactly 2 items: {a}, {b}",
            [var a, var b, ..] => $"3 or more items: {a}, {b}"
        };
    }

    [Fact]
    public void TestDeconstructFailureOnInsufficientElements()
    {
        SchemeList<int> single = [42]; // Only 1 element

        // Attempting to match 3 elements using non-null rest check should FAIL and fall through to default
        string result = single switch
        {
            // Requires 3 elements (c1, c2, c3). Since single has only 1 element, cdr is null, so { } rest fails!
            (var c1, var c2, var c3, { } rest) => "Matched 3 elements",
            // Requires 2 elements (c1, c2). Since single has only 1 element, cdr is null, so { } rest fails!
            (var c1, var c2, { } rest) => "Matched 2 elements",
            // Requires 1 element (c1). Single has 1 element, so cdr is Empty (non-null), { } rest succeeds!
            (var c1, { } rest) => $"Matched 1 element: {c1}",
            _ => "Fall through"
        };

        Assert.Equal("Matched 1 element: 42", result);
    }

    [Fact]
    public void TestCollectionExpressionSyntax()
    {
        SchemeList<int> numbers = [10, 20, 30, 40];
        Assert.Equal(4, numbers.Length);
        Assert.Equal(10, numbers.Car);
        Assert.Equal(20, numbers.Cdr.Car);
        Assert.Equal(30, numbers.Cdr.Cdr.Car);
        Assert.Equal(40, numbers.Cdr.Cdr.Cdr.Car);
        Assert.True(numbers.Cdr.Cdr.Cdr.Cdr.IsEmpty);
    }

    [Fact]
    public void TestUtilityMethods_Reverse()
    {
        SchemeList<int> original = [1, 2, 3, 4, 5];

        var reversed = original.Reverse();
        Assert.Equal(SchemeList.Create([5, 4, 3, 2, 1]), reversed);
    }

    [Fact]
    public void TestToString_SchemeFormat()
    {
        SchemeList<int> empty = Empty<int>();
        Assert.Equal("()", empty.ToString());

        SchemeList<int> list = [1, 2, 3];
        Assert.Equal("(1 2 3)", list.ToString());
    }

    [Fact]
    public void TestStackSafety_LargeList()
    {
        int count = 100_000;
        int[] arr = new int[count];
        for (int i = 0; i < count; i++) arr[i] = i;

        SchemeList<int> largeList = SchemeList.FromEnumerable(arr);

        Assert.Equal(count, largeList.Length);

        // Enumerator stack safety
        long sum = 0;
        long countIterated = 0;
        foreach (var x in largeList)
        {
            sum += x;
            countIterated++;
        }
        long expectedSum = (long)count * (count - 1) / 2;
        Assert.Equal(expectedSum, sum);
        Assert.Equal(count, countIterated);

        // Reverse stack safety
        var rev = largeList.Reverse();
        Assert.Equal(count - 1, rev.Car);
    }

    [Fact]
    public void TestStaticAPI()
    {
        var list = SchemeList.Create([1, 2, 3, 4, 5]);

        Assert.False(SchemeList.IsEmpty(list));
        Assert.Equal(1, SchemeList.Car(list));
        Assert.Equal(1, SchemeList.Head(list));
        Assert.Equal(SchemeList.Create([2, 3, 4, 5]), SchemeList.Cdr(list));
        Assert.Equal(SchemeList.Create([2, 3, 4, 5]), SchemeList.Tail(list));
        Assert.Equal(5, SchemeList.Length(list));
        Assert.Equal(5, SchemeList.Count(list));
        Assert.Equal(3, SchemeList.Item(list, 2));

        Assert.Equal(SchemeList.Create([5, 4, 3, 2, 1]), SchemeList.Reverse(list));

        Assert.Throws<ArgumentNullException>(() => SchemeList.Car<int>(null!));
        Assert.Throws<ArgumentNullException>(() => SchemeList.Cdr<int>(null!));
    }
}
