using Xunit;
using SchemeList;

namespace SchemeList.Tests;

public class ListAccumulatorTests
{
    [Fact]
    public void TestEmpty_ReturnsEmptyList()
    {
        var acc = ListAccumulatorModule.Empty<int>();
        Assert.True(ListAccumulatorModule.ToList(acc).IsEmpty);
    }

    [Fact]
    public void TestOneItem()
    {
        var acc = ListAccumulatorModule.Add(ListAccumulatorModule.Empty<int>(), 7);
        var list = ListAccumulatorModule.ToList(acc);
        Assert.Equal(SchemeList.Create([7]), list);
        Assert.True(list.Cdr.IsEmpty);
    }

    [Fact]
    public void TestItemsInOrder()
    {
        var acc = ListAccumulatorModule.Empty<int>();
        for (int i = 1; i <= 100; i++)
        {
            acc = ListAccumulatorModule.Add(acc, i);
        }
        var list = ListAccumulatorModule.ToList(acc);
        Assert.Equal(100, list.Length);
        int expected = 1;
        foreach (var x in list)
        {
            Assert.Equal(expected++, x);
        }
    }
}
