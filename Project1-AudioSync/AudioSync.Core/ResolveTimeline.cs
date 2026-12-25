using System.Globalization;
using System.Xml.Linq;

namespace AudioSync.Core;

public sealed record ResolveClip(string Path, double OffsetSeconds, MediaInfo Info, double SourceIn = 0, double? SourceOut = null);
public readonly record struct FrameRate(int Numerator, int Denominator)
{
    public double FramesPerSecond => (double)Numerator / Denominator;
    public string Duration => $"{Denominator}/{Numerator}s";

    public static FrameRate ParseOrDefault(string? text)
    {
        var parts = text?.Split('/');
        if (parts is { Length: 2 } && int.TryParse(parts[0], out int n) &&
            int.TryParse(parts[1], out int d) && d > 0 && n > 0 && (double)n / d is >= 1 and <= 240)
            return new FrameRate(n, d);
        return new FrameRate(25, 1);
    }

    public long Frames(double seconds) => (long)Math.Round(seconds * FramesPerSecond, MidpointRounding.AwayFromZero);

    public long TimecodeFrames(string? timecode)
    {
        if (timecode is not { Length: 11 } || timecode[2] != ':' || timecode[5] != ':' ||
            timecode[8] is not (':' or ';') ||
            !int.TryParse(timecode.AsSpan(0, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int hours) ||
            !int.TryParse(timecode.AsSpan(3, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) ||
            !int.TryParse(timecode.AsSpan(6, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) ||
            !int.TryParse(timecode.AsSpan(9, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int frames))
            return 0;

        int nominal = (int)Math.Round(FramesPerSecond);
        if (minutes >= 60 || seconds >= 60 || frames >= nominal)
            return 0;

        int elapsedMinutes = hours * 60 + minutes;
        long total = ((long)elapsedMinutes * 60 + seconds) * nominal + frames;
        if (timecode[8] == ';' && nominal is 30 or 60 &&
            (long)Numerator * 1001 == (long)nominal * 1000 * Denominator)
        {
            int skipped = nominal / 15;
            if (minutes % 10 != 0 && seconds == 0 && frames < skipped)
                return 0;
            total -= skipped * (elapsedMinutes - elapsedMinutes / 10);
        }

        return total;
    }

    public string Time(long frames)
    {
        long numerator = checked(frames * Denominator);
        if (numerator % Numerator == 0)
            return FormattableString.Invariant($"{numerator / Numerator}s");

        long a = Math.Abs(numerator), b = Numerator;
        while (b != 0) (a, b) = (b, a % b);
        return FormattableString.Invariant($"{numerator / a}/{Numerator / a}s");
    }
}

public static class ResolveTimeline
{
    public static XDocument Create(string name, IReadOnlyList<ResolveClip> clips)
    {
        if (clips.Count == 0 || clips.Any(clip => !double.IsFinite(clip.OffsetSeconds) ||
            clip.Info.Duration is null || clip.Info.Duration <= TimeSpan.Zero ||
            clip.Info.Width is null || clip.Info.Height is null ||
            !double.IsFinite(clip.SourceIn) || clip.SourceIn < 0 ||
            (clip.SourceOut is double trimEnd && (!double.IsFinite(trimEnd) || trimEnd > clip.Info.Duration.Value.TotalSeconds + 0.000001)) ||
            (clip.SourceOut ?? clip.Info.Duration.Value.TotalSeconds) <= clip.SourceIn))
            throw new InvalidDataException("Для экспорта нужны видеоклипы с известной длительностью и позицией.");

        var rate = FrameRate.ParseOrDefault(clips[0].Info.VideoFrameRate);
        var resources = new XElement("resources", Format("r1", clips[0].Info, rate));
        var spineGap = new XElement("gap", new XAttribute("name", "AudioSync"),
            new XAttribute("offset", "0s"), new XAttribute("start", "0s"));
        double origin = clips.Min(clip => clip.OffsetSeconds);
        long end = 0;

        for (int i = 0; i < clips.Count; i++)
        {
            var clip = clips[i];
            var sourceRate = FrameRate.ParseOrDefault(clip.Info.VideoFrameRate);
            string formatId = "r" + (2 + 2 * i);
            string assetId = "r" + (3 + 2 * i);
            string filename = Path.GetFileName(clip.Path);
            string sourceDuration = sourceRate.Time(Math.Max(1, sourceRate.Frames(clip.Info.Duration!.Value.TotalSeconds)));
            long sourceStart = sourceRate.TimecodeFrames(clip.Info.SourceTimecode);
            resources.Add(Format(formatId, clip.Info, sourceRate));
            var asset = new XElement("asset", new XAttribute("id", assetId), new XAttribute("name", filename),
                new XAttribute("start", sourceRate.Time(sourceStart)), new XAttribute("duration", sourceDuration),
                new XAttribute("hasVideo", "1"), new XAttribute("format", formatId));
            if (clip.Info.HasAudio)
            {
                asset.Add(new XAttribute("hasAudio", "1"), new XAttribute("audioSources", "1"),
                    new XAttribute("audioChannels", clip.Info.AudioChannels ?? 2),
                    new XAttribute("audioRate", clip.Info.AudioSampleRate ?? 48000));
            }

            asset.Add(new XElement("media-rep", new XAttribute("kind", "original-media"),
                new XAttribute("src", new Uri(Path.GetFullPath(clip.Path)).AbsoluteUri)));
            resources.Add(asset);
            long start = rate.Frames(clip.OffsetSeconds - origin);
            double visibleDuration = (clip.SourceOut ?? clip.Info.Duration.Value.TotalSeconds) - clip.SourceIn;
            long duration = Math.Max(1, rate.Frames(visibleDuration));
            string sourceIn = sourceRate.Time(sourceStart + sourceRate.Frames(clip.SourceIn));
            end = Math.Max(end, start + duration);
            spineGap.Add(new XElement("asset-clip", new XAttribute("name", filename),
                new XAttribute("ref", assetId), new XAttribute("lane", clips.Count - i),
                new XAttribute("offset", rate.Time(start)), new XAttribute("start", sourceIn),
                new XAttribute("duration", rate.Time(duration)), new XAttribute("format", formatId)));
        }

        spineGap.SetAttributeValue("duration", rate.Time(end));
        var sequence = new XElement("sequence", new XAttribute("format", "r1"),
            new XAttribute("duration", rate.Time(end)), new XAttribute("tcStart", "0s"),
            new XAttribute("tcFormat", "NDF"), new XElement("spine", spineGap));
        return new XDocument(new XDeclaration("1.0", "UTF-8", null),
            new XDocumentType("fcpxml", null, null, null),
            new XElement("fcpxml", new XAttribute("version", "1.9"), resources,
                new XElement("library", new XElement("event", new XAttribute("name", "AudioSync"),
                    new XElement("project", new XAttribute("name", name), sequence)))));
    }

    public static Task ExportAsync(string path, IReadOnlyList<ResolveClip> clips) =>
        ProjectFiles.WriteAsync(path, Create(Path.GetFileNameWithoutExtension(path), clips).ToString());

    private static XElement Format(string id, MediaInfo info, FrameRate rate) =>
        new("format", new XAttribute("id", id), new XAttribute("frameDuration", rate.Duration),
            new XAttribute("width", info.Width!.Value), new XAttribute("height", info.Height!.Value));
}
