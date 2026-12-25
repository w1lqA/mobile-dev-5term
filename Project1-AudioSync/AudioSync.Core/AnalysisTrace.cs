using System.Numerics;

namespace AudioSync.Core;

public sealed record AnalysisPoint(double ReferenceTime, double SourceTime);
public sealed record AnalysisCandidate(double Offset, double Confidence, AnalysisPoint[] Points);
public sealed record AnalysisProgress(string Stage, Spectrogram? Reference = null, Spectrogram? Candidate = null,
    AnalysisCandidate[]? Matches = null);

public sealed record Spectrogram(double SourceStart, double Duration, double MaxHz, byte[,] Intensity)
{
    public static Spectrogram Create(AudioData audio, double sourceStart, CancellationToken token)
    {
        const int size = 256, bands = 64;
        int columns = Math.Clamp(audio.Samples.Length / 64, 1, 420);
        var values = new byte[columns, bands];
        var fft = new Complex[size];
        var window = Enumerable.Range(0, size).Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (size - 1))).ToArray();
        for (int column = 0; column < columns; column++)
        {
            token.ThrowIfCancellationRequested();
            int start = (int)((long)column * audio.Samples.Length / columns) - size / 2;
            for (int i = 0; i < size; i++)
            {
                int index = start + i;
                fft[i] = index >= 0 && index < audio.Samples.Length ? audio.Samples[index] * window[i] : 0;
            }

            for (int i = 1, reverse = 0; i < size; i++)
            {
                int bit = size / 2;
                while ((reverse & bit) != 0) { reverse ^= bit; bit >>= 1; }
                reverse ^= bit;
                if (i < reverse) (fft[i], fft[reverse]) = (fft[reverse], fft[i]);
            }
            for (int width = 2; width <= size; width *= 2)
            {
                int half = width / 2;
                var step = Complex.FromPolarCoordinates(1, -2 * Math.PI / width);
                for (int block = 0; block < size; block += width)
                {
                    var factor = Complex.One;
                    for (int i = 0; i < half; i++)
                    {
                        var even = fft[block + i];
                        var odd = factor * fft[block + half + i];
                        fft[block + i] = even + odd;
                        fft[block + half + i] = even - odd;
                        factor *= step;
                    }
                }
            }

            for (int band = 0; band < bands; band++)
            {
                double magnitude = Math.Max(fft[band * 2].Magnitude, fft[band * 2 + 1].Magnitude) / (size / 4.0);
                double db = 20 * Math.Log10(Math.Max(1e-8, magnitude));
                values[column, band] = (byte)Math.Clamp((db + 75) * 255 / 75, 0, 255);
            }
        }
        return new(sourceStart, (double)audio.Samples.Length / audio.SampleRate, audio.SampleRate / 2.0, values);
    }
}
