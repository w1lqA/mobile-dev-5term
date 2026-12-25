using System.ComponentModel;
using System.Diagnostics;
using System.Buffers.Binary;

namespace AudioSync.Core;

public sealed record AudioData(float[] Samples, int SampleRate);

public sealed class FfmpegAudioExtractor
{
    public async Task<AudioData> ExtractAsync(string path, int sampleRate = 16000,
        CancellationToken cancellationToken = default, double sourceStart = 0, double? sourceDuration = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        if (!double.IsFinite(sourceStart) || sourceStart < 0)
            throw new ArgumentOutOfRangeException(nameof(sourceStart));
        if (sourceDuration is double duration && (!double.IsFinite(duration) || duration <= 0))
            throw new ArgumentOutOfRangeException(nameof(sourceDuration));
        cancellationToken.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        if (!File.Exists(path))
            throw new FileNotFoundException("Медиафайл не найден.", path);

        var startInfo = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        var arguments = new List<string> { "-nostdin", "-v", "error" };
        if (sourceStart > 0)
            arguments.AddRange(["-ss", Invariant(sourceStart)]);
        arguments.AddRange(["-i", path]);
        if (sourceDuration is double limit)
            arguments.AddRange(["-t", Invariant(limit)]);
        arguments.AddRange(["-map", "0:a:0", "-vn", "-ac", "1", "-ar",
            sampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture), "-f", "s16le", "pipe:1"]);
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception error)
        {
            throw new IOException("Не удалось запустить FFmpeg. Проверьте, что он доступен через PATH.", error);
        }

        using var pcm = new MemoryStream();
        var outputTask = process.StandardOutput.BaseStream.CopyToAsync(pcm, cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await Task.WhenAll(outputTask, errorTask, process.WaitForExitAsync(cancellationToken))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }

        if (process.ExitCode != 0)
            throw new InvalidDataException($"FFmpeg не смог извлечь звук (код {process.ExitCode}): {(await errorTask).Trim()}");
        if (pcm.Length == 0 || pcm.Length % 2 != 0)
            throw new InvalidDataException("FFmpeg вернул пустой или неполный PCM-поток.");

        return new AudioData(Decode(pcm), sampleRate);
    }

    private static string Invariant(double value) => value.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);

    private static float[] Decode(MemoryStream pcm)
    {
        var bytes = pcm.GetBuffer().AsSpan(0, checked((int)pcm.Length));
        var samples = new float[bytes.Length / 2];
        for (var index = 0; index < samples.Length; index++)
            samples[index] = BinaryPrimitives.ReadInt16LittleEndian(bytes[(2 * index)..]) / 32768f;

        return samples;
    }
}
