using AudioSync.Core;
using Xunit;

namespace AudioSync.Tests;

public sealed class TimelineAlignmentTests
{
    [Fact]
    public void RangeCropsLongReferenceAndReturnsSourceZeroAfterTrim()
    {
        var request = AlignmentRequest.Create(new ClipTiming(0, 0, 900),
            new ClipTiming(53.3, 0.5, 4), new TimeRange(52, 58), 53.3, 2);
        Assert.NotNull(request);
        Assert.Equal(6, request.Value.ReferenceSource.Length, 8);
        Assert.Equal(3.5, request.Value.CandidateSource.Length, 8);
        Assert.Equal(53, request.Value.SourceZeroFromLag(1.5), 8);
        Assert.Null(AlignmentRequest.Create(new ClipTiming(0, 0, 900), new ClipTiming(53.3, 0.5, 4),
            new TimeRange(500, 510), 53.3, 2));
    }

    [Fact]
    public void WideRangeCanSearchAClipBeyondTheOrdinaryOffsetLimit()
    {
        var request = AlignmentRequest.Create(new ClipTiming(0, 0, 180), new ClipTiming(0, 0, 5),
            new TimeRange(120, 126), 0, 43, searchWholeClip: true);
        Assert.NotNull(request);
        Assert.Equal(120, request.Value.ReferenceSource.Start);
        Assert.Equal(124, request.Value.SourceZeroFromLag(4));
    }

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
