using AudioSync.Core;
using Xunit;

namespace AudioSync.Tests;

public sealed class ResolveTimelineTests
{
    [Fact]
    public void NormalizesNegativeOffsetsAndPreservesOrderedLanesAndMedia()
    {
        var info = new MediaInfo(TimeSpan.FromSeconds(4), 1920, 1080, true, "25/1", 2, 48000);
        var clips = new[]
        {
            new ResolveClip(Path.GetFullPath("reference.mp4"), 0, info),
            new ResolveClip(Path.GetFullPath("камера #2.mp4"), 0.5, info),
            new ResolveClip(Path.GetFullPath("earlier.mp4"), -0.75, info)
        };

        var doc = ResolveTimeline.Create("Demo", clips);
        var timeline = doc.Descendants("asset-clip").ToArray();
        Assert.Equal(new[] { "3", "2", "1" }, timeline.Select(clip => (string?)clip.Attribute("lane")));
        Assert.Equal(new[] { "19/25s", "31/25s", "0s" }, timeline.Select(clip => (string?)clip.Attribute("offset")));
        Assert.Contains("%23", doc.Descendants("media-rep").ElementAt(1).Attribute("src")!.Value);
        Assert.Equal("1/25s", doc.Descendants("format").First().Attribute("frameDuration")!.Value);
    }

    [Fact]
    public void PreservesFractionalFrameRate()
    {
        var rate = FrameRate.ParseOrDefault("30000/1001");
        Assert.Equal("1001/30000s", rate.Duration);
        Assert.Equal("1001/1000s", rate.Time(30));
        Assert.Equal(30, rate.Frames(1));
    }
    [Fact]
    public void ExportsEmbeddedTimecodeWithoutMovingOrUntrimmingTheClip()
    {
        var info = new MediaInfo(TimeSpan.FromSeconds(60), 1280, 720, true, "24/1",
            SourceTimecode: "01:00:31:18");
        var doc = ResolveTimeline.Create("Timecode", [
            new ResolveClip(Path.GetFullPath("anchor.mov"), 0, info),
            new ResolveClip(Path.GetFullPath("camera.mov"), 7, info, 5, 15)]);
        var asset = doc.Descendants("asset").Last();
        var clip = doc.Descendants("asset-clip").Last();
        Assert.Equal("14527/4s", (string?)asset.Attribute("start"));
        Assert.Equal("14547/4s", (string?)clip.Attribute("start"));
        Assert.Equal("7s", (string?)clip.Attribute("offset"));
        Assert.Equal("10s", (string?)clip.Attribute("duration"));
    }

    [Theory]
    [InlineData("00:01:00;02", 1800)]
    [InlineData("00:10:00;00", 17982)]
    public void ConvertsDropFrameLabelsToFrameCounts(string timecode, long frames)
    {
        Assert.Equal(frames, new FrameRate(30000, 1001).TimecodeFrames(timecode));
    }
}
