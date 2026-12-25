namespace AudioSync.Core;

public readonly record struct WavePeak(float Min, float Max);

public sealed record Waveform(double Seconds, WavePeak[] Peaks)
{
    public static Waveform Create(AudioData audio, int points = 1200, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(points);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(audio.SampleRate);
        int count = Math.Min(points, audio.Samples.Length);
        var peaks = new WavePeak[count];
        for (int bucket = 0; bucket < count; bucket++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int start = (int)((long)bucket * audio.Samples.Length / count);
            int end = (int)((long)(bucket + 1) * audio.Samples.Length / count);
            float min = audio.Samples[start], max = min;
            for (int index = start + 1; index < end; index++)
            {
                min = Math.Min(min, audio.Samples[index]);
                max = Math.Max(max, audio.Samples[index]);
            }
            peaks[bucket] = new WavePeak(min, max);
        }

        return new Waveform((double)audio.Samples.Length / audio.SampleRate, peaks);
    }
}
