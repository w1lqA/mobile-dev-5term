using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace AudioSync.Core;

public sealed record MediaInfo(TimeSpan? Duration, int? Width, int? Height, bool HasAudio, string? VideoFrameRate = null, int? AudioChannels = null, int? AudioSampleRate = null, string? SourceTimecode = null);

public sealed class FfprobeMediaInfoProvider
{
    public async Task<MediaInfo> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var options = new ProcessStartInfo("ffprobe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-v", "error", "-show_entries",
            "stream=codec_type,width,height,avg_frame_rate,channels,sample_rate:stream_tags=timecode:format=duration:format_tags=timecode", "-of", "json", Path.GetFullPath(path) })
            options.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = options };
        try
        {
            process.Start();
        }
        catch (Win32Exception error)
        {
            throw new IOException("Не удалось запустить FFprobe. Проверьте PATH.", error);
        }

        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await Task.WhenAll(output, errors, process.WaitForExitAsync(cancellationToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        if (process.ExitCode != 0)
            throw new InvalidDataException($"FFprobe не смог прочитать файл: {(await errors).Trim()}");

        using var document = JsonDocument.Parse(await output);
        return Parse(document.RootElement);
    }

    private static MediaInfo Parse(JsonElement root)
    {
        int? width = null, height = null;
        bool hasAudio = false;
        string? frameRate = null, videoTimecode = null, dataTimecode = null;
        int? channels = null, sampleRate = null;
        if (root.TryGetProperty("streams", out var streams))
        {
            foreach (var stream in streams.EnumerateArray())
            {
                if (!stream.TryGetProperty("codec_type", out var type))
                    continue;

                if (type.GetString() == "data") dataTimecode ??= ReadTimecode(stream);
                if (type.GetString() == "audio" && !hasAudio)
                {
                    hasAudio = true;
                    if (stream.TryGetProperty("channels", out var channelValue) && channelValue.TryGetInt32(out var count))
                        channels = count;
                    if (stream.TryGetProperty("sample_rate", out var rateValue) && int.TryParse(rateValue.GetString(), out var rate))
                        sampleRate = rate;
                }
                if (type.GetString() == "video" && width is null &&
                    stream.TryGetProperty("width", out var w) && w.TryGetInt32(out var pixelsWide) &&
                    stream.TryGetProperty("height", out var h) && h.TryGetInt32(out var pixelsHigh))
                {
                    if (stream.TryGetProperty("avg_frame_rate", out var fps)) frameRate = fps.GetString();
                    videoTimecode = ReadTimecode(stream);
                    width = pixelsWide;
                    height = pixelsHigh;
                }
            }
        }

        TimeSpan? duration = null;
        if (root.TryGetProperty("format", out var format) &&
            format.TryGetProperty("duration", out var value) &&
            double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
            seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds)
            duration = TimeSpan.FromSeconds(seconds);

        return new MediaInfo(duration, width, height, hasAudio, frameRate, channels, sampleRate,
            videoTimecode ?? dataTimecode ?? ReadTimecode(format));
    }

    private static string? ReadTimecode(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("tags", out var tags))
            return null;
        return tags.EnumerateObject().FirstOrDefault(tag => tag.Name.Equals("timecode", StringComparison.OrdinalIgnoreCase))
            .Value is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    }
}
