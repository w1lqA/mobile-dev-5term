using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using NAudio.Wave;

namespace AudioSync.Desktop;

internal static class PreviewDecoder
{
    internal const int Width = 320;
    internal const int Height = 180;
    internal const int FramesPerSecond = 15;

    public static WriteableBitmap CreateSurface() =>
        new(new PixelSize(Width, Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);

    public static async Task<WriteableBitmap?> PosterAsync(string path, double seconds, CancellationToken token)
    {
        var bytes = new byte[Width * Height * 4];
        bool read = await ReadVideo(path, seconds, true, (_, frame) =>
        {
            frame.CopyTo(bytes, 0);
            return Task.CompletedTask;
        }, token);
        if (!read) return null;
        var bitmap = CreateSurface();
        Paint(bitmap, bytes);
        return bitmap;
    }

    public static void Paint(WriteableBitmap bitmap, byte[] frame)
    {
        using var buffer = bitmap.Lock();
        for (int row = 0; row < Height; row++)
            Marshal.Copy(frame, row * Width * 4, buffer.Address + row * buffer.RowBytes, Width * 4);
    }

    public static Task<bool> ReadVideo(string path, double seconds, bool singleFrame,
        Func<int, byte[], Task> onFrame, CancellationToken token, double? duration = null)
    {
        string resample = singleFrame ? "" : $"fps={FramesPerSecond},";
        var parameters = new List<string>
        {
            "-an", "-sn", "-map", "0:v:0", "-threads", "1",
            "-vf", $"{resample}scale={Width}:{Height}:force_original_aspect_ratio=decrease,pad={Width}:{Height}:(ow-iw)/2:(oh-ih)/2,setsar=1"
        };
        if (singleFrame) parameters.AddRange(["-frames:v", "1"]);
        if (duration is double limit) parameters.AddRange(["-t", Seconds(limit)]);
        parameters.AddRange(["-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1"]);

        return Read(path, seconds, parameters, async stream =>
        {
            var bytes = new byte[Width * Height * 4];
            for (int index = 0; ; index++)
            {
                if (!await ReadFrame(stream, bytes, token).ConfigureAwait(false))
                    return index > 0;
                await onFrame(index, bytes).ConfigureAwait(false);
                if (singleFrame)
                    return true;
            }
        }, token);
    }

    public static Task PlayAudio(string path, double start, double delay, double duration, Func<float> volume, CancellationToken token)
    {
        return Read(path, start, ["-vn", "-map", "0:a:0", "-t", Seconds(duration), "-ac", "2", "-ar", "48000", "-f", "s16le", "pipe:1"],
            async stream =>
            {
                var provider = new BufferedWaveProvider(new WaveFormat(48000, 16, 2));
                using var output = new WaveOutEvent { DesiredLatency = 90, NumberOfBuffers = 3 };
                output.Init(provider);
                var buffer = new byte[9600];
                if (delay > 0)
                    await Task.Delay(TimeSpan.FromSeconds(delay), token).ConfigureAwait(false);
                output.Volume = volume();
                bool started = false;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (provider.BufferedDuration.TotalMilliseconds > 220)
                    {
                        output.Volume = volume();
                        await Task.Delay(20, token).ConfigureAwait(false);
                        continue;
                    }
                    int count = 0;
                    while (count < buffer.Length)
                    {
                        int bytes = await stream.ReadAsync(buffer.AsMemory(count), token).ConfigureAwait(false);
                        if (bytes == 0) break;
                        count += bytes;
                    }
                    if (count < 4)
                        break;
                    provider.AddSamples(buffer, 0, count - count % 4);
                    if (!started)
                    {
                        output.Play();
                        started = true;
                    }
                    output.Volume = volume();
                    if (count < buffer.Length)
                        break;
                }
                if (started)
                    await Task.Delay(provider.BufferedDuration + TimeSpan.FromMilliseconds(90), token).ConfigureAwait(false);
                return started;
            }, token);
    }

    private static string Seconds(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    private static async Task<bool> ReadFrame(Stream stream, byte[] bytes, CancellationToken token)
    {
        int position = 0;
        while (position < bytes.Length)
        {
            int read = await stream.ReadAsync(bytes.AsMemory(position), token).ConfigureAwait(false);
            if (read == 0) return false;
            position += read;
        }
        return true;
    }

    private static async Task<bool> Read(string path, double seconds, IEnumerable<string> arguments,
        Func<Stream, Task<bool>> consume, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("ffmpeg")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            }
        };
        foreach (string value in new[] { "-nostdin", "-v", "error", "-filter_threads", "1", "-threads", "1", "-ss",
            Math.Max(0, seconds).ToString("0.######", CultureInfo.InvariantCulture), "-i", path }.Concat(arguments))
            process.StartInfo.ArgumentList.Add(value);

        try { process.Start(); }
        catch (Win32Exception error) { throw new IOException("FFmpeg не найден в PATH.", error); }
        var diagnostics = process.StandardError.ReadToEndAsync();
        try
        {
            bool result = await consume(process.StandardOutput.BaseStream).ConfigureAwait(false);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            var errors = await diagnostics.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidDataException(errors.Trim());
            return result;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            await diagnostics.ConfigureAwait(false);
        }
    }
}
