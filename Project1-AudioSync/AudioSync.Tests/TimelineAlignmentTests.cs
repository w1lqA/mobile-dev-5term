using AudioSync.Core;
using Xunit;

namespace AudioSync.Tests;

public sealed class TimelineAlignmentTests
{
    [Fact]
    public void TrimKeepsSourceOriginAndExportsSourceIn()
    {
        var timing = new ClipTiming(10, 0, 8).Trim(true, 12, 8, 0.04).Trim(false, 16, 8, 0.04);
        Assert.Equal(10, timing.SourceZero);
        Assert.Equal(new TimeRange(12, 16), timing.Visible);
        var info = new MediaInfo(TimeSpan.FromSeconds(8), 320, 180, true, "25/1");
        var doc = ResolveTimeline.Create("Trim", [
            new ResolveClip(Path.GetFullPath("anchor.mp4"), 0, info),
            new ResolveClip(Path.GetFullPath("other.mp4"), timing.Visible.Start, info, timing.SourceIn, timing.SourceOut)]);
        var element = doc.Descendants("asset-clip").Last();
        Assert.Equal("12s", (string?)element.Attribute("offset"));
        Assert.Equal("2s", (string?)element.Attribute("start"));
        Assert.Equal("4s", (string?)element.Attribute("duration"));
    }
}
