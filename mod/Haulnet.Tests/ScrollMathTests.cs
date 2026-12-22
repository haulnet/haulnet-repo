using Xunit;

namespace Haulnet.Tests;

/// <summary>Numbers of the game's region page: a bar with the handle between 10 and 177.</summary>
public class ScrollMathTests
{
    private const float Low = 10f;
    private const float High = 177f;

    [Theory]
    [InlineData(High, 0f)]
    [InlineData(Low, 47f)]
    [InlineData(93.5f, 23.5f)]
    [InlineData(500f, 0f)]
    [InlineData(-500f, 47f)]
    public void OffsetGrowsFromTheTop(float handle, float expected) =>
        Assert.Equal(expected, ScrollMath.Offset(handle, Low, High, 47f), 3);

    [Theory]
    [InlineData(47f)]
    [InlineData(400f)]
    public void MeasuringTheSameListAgainMovesNothing(float range)
    {
        foreach (var handle in new[] { Low, 40f, 93.4f, 135.2f, High })
        {
            Assert.Equal(handle, ScrollMath.Handle(ScrollMath.Offset(handle, Low, High, range), Low, High, range), 3);
        }
    }

    [Fact]
    public void AListThatGrewKeepsTheSameRowsInView()
    {
        var offset = ScrollMath.Offset(Low, Low, High, 47f);
        var handle = ScrollMath.Handle(offset, Low, High, 200f);
        Assert.True(handle > Low);
        Assert.Equal(offset, ScrollMath.Offset(handle, Low, High, 200f), 3);
    }

    [Fact]
    public void AListThatShrankStopsAtItsEnd() =>
        Assert.Equal(Low, ScrollMath.Handle(200f, Low, High, 47f));

    [Fact]
    public void AnUnmeasuredListStartsAtTheTop()
    {
        Assert.Equal(0f, ScrollMath.Offset(33f, Low, High, 0f));
        Assert.Equal(0f, ScrollMath.Offset(33f, Low, High, -40f));
        Assert.Equal(High, ScrollMath.Handle(0f, Low, High, 47f));
        Assert.Equal(High, ScrollMath.Handle(30f, Low, High, 0f));
    }
}
