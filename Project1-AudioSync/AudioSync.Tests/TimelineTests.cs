using AudioSync.Core;
using Xunit;

namespace AudioSync.Tests;

public sealed class TimelineTests
{
    [Theory]
    [InlineData(0, -3, -3)]
    [InlineData(0, 3, 3)]
    [InlineData(5, -3, 2)]
    public void ConvertsClipTimeToSessionTime(int clipTime, int offset, int expected)
    {
        Assert.Equal(TimeSpan.FromSeconds(expected),
            Timeline.ToSessionTime(TimeSpan.FromSeconds(clipTime), TimeSpan.FromSeconds(offset)));
    }
}

