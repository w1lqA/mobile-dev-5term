using System.Runtime.InteropServices;
using AudioSync.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace AudioSync.Desktop;

public sealed partial class MainWindow
{
    private readonly List<AnalysisPair> analysisPairs = [];
    private bool switchingAnalysis;

    private void ToggleAnalysis(object? sender, RoutedEventArgs args) => AnalysisPane.IsVisible = !AnalysisPane.IsVisible;

    private void ResetAnalysis()
    {
        analysisPairs.Clear();
        AnalysisClips.ItemsSource = null;
        ShowAnalysisPair(null);
    }

    private AnalysisPair StartAnalysis(ClipRow reference, ClipRow camera)
    {
        var pair = new AnalysisPair(reference, camera);
        analysisPairs.Add(pair);
        switchingAnalysis = true;
        AnalysisClips.ItemsSource = analysisPairs.Select(p => p.Camera.Name).ToArray();
        AnalysisClips.SelectedIndex = analysisPairs.Count - 1;
        switchingAnalysis = false;
        ShowAnalysisPair(pair);
        return pair;
    }

    private AnalysisPair? SelectedAnalysis => AnalysisClips.SelectedIndex is var index && index >= 0 &&
        index < analysisPairs.Count ? analysisPairs[index] : null;

    private void AnalysisClipChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (!switchingAnalysis) ShowAnalysisPair(SelectedAnalysis);
    }

    private void ReceiveAnalysis(AnalysisPair pair, AnalysisProgress progress)
    {
        pair.Stage = progress.Stage;
        pair.Ref = progress.Reference ?? pair.Ref;
        pair.Clip = progress.Candidate ?? pair.Clip;
        pair.Matches = progress.Matches ?? pair.Matches;
        if (pair == SelectedAnalysis)
            ShowAnalysisPair(pair);
    }

    private void ShowAnalysisPair(AnalysisPair? pair)
    {
        AnalysisStage.Text = pair?.Stage ?? "Запустите синхронизацию, чтобы увидеть анализ.";
        AnalysisSource.Text = pair is null ? "" : $"Эталон: {pair.Reference.Name} · {Format(pair.Reference)}\nКамера: {pair.Camera.Name} · {Format(pair.Camera)}\nАнализ: моно PCM · 5 512 Гц";
        int previous = AnalysisCandidates.SelectedIndex;
        switchingAnalysis = true;
        AnalysisCandidates.ItemsSource = pair?.Matches.Select(m =>
            $"Сдвиг {m.Offset:+0.000;-0.000;0.000} с · оценка {m.Confidence:F2} · {m.Points.Length} точек").ToArray();
        AnalysisCandidates.SelectedIndex = pair is { Matches.Length: > 0 } ? Math.Clamp(previous, 0, pair.Matches.Length - 1) : -1;
        switchingAnalysis = false;
        ShowAnalysisCandidate();
    }

    private static string Format(ClipRow row) => row.Info is { AudioSampleRate: int rate } info
        ? $"{rate:N0} Гц · {info.AudioChannels?.ToString() ?? "?"} кан." : "частота неизвестна";

    private void AnalysisCandidateChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (!switchingAnalysis) ShowAnalysisCandidate();
    }

    private void ShowAnalysisCandidate()
    {
        var pair = SelectedAnalysis;
        int index = AnalysisCandidates.SelectedIndex;
        var points = pair is not null && index >= 0 && index < pair.Matches.Length ? pair.Matches[index].Points : [];
        ReferenceSpectrum.Update(pair?.Ref, points.Select(p => p.ReferenceTime).ToArray(), time =>
            Seek(time + (pair?.Reference.Position ?? 0)));
        CameraSpectrum.Update(pair?.Clip, points.Select(p => p.SourceTime).ToArray(), time =>
            Seek(time + (pair?.Camera.Position ?? 0)));
        AnalysisPoints.ItemsSource = points;
    }

    private void AnalysisPointChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (AnalysisPoints.SelectedItem is AnalysisPoint point && SelectedAnalysis is { } pair)
            Seek(pair.Reference.Position + point.ReferenceTime);
    }

    private sealed class AnalysisPair(ClipRow reference, ClipRow camera)
    {
        public ClipRow Reference { get; } = reference;
        public ClipRow Camera { get; } = camera;
        public string Stage { get; set; } = "Подготовка…";
        public Spectrogram? Ref { get; set; }
        public Spectrogram? Clip { get; set; }
        public AnalysisCandidate[] Matches { get; set; } = [];
    }
}

public sealed class AnalysisSpectrum : Control
{
    private static readonly IPen Marker = new Pen(Brushes.Aquamarine);
    private Spectrogram? spectrum;
    private WriteableBitmap? bitmap;
    private double[] marks = [];
    private Action<double>? seek;

    public void Update(Spectrogram? value, double[] positions, Action<double> seekTo)
    {
        marks = positions;
        seek = seekTo;
        if (spectrum != value)
        {
            spectrum = value;
            bitmap?.Dispose();
            bitmap = value is null ? null : Paint(value);
            ToolTip.SetTip(this, value is null ? null : $"Исходник [{value.SourceStart:F2}–{value.SourceStart + value.Duration:F2}] с · 0–{value.MaxHz:F0} Гц");
        }
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        if (bitmap is null || spectrum is not { Duration: > 0 } view) return;
        context.DrawImage(bitmap, new Rect(Bounds.Size));
        foreach (double time in marks)
        {
            double x = (time - view.SourceStart) / view.Duration * Bounds.Width;
            if (x >= 0 && x <= Bounds.Width)
                context.DrawLine(Marker, new Point(x, Bounds.Height - 10), new Point(x, Bounds.Height));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (spectrum is null || Bounds.Width <= 0 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        seek?.Invoke(spectrum.SourceStart + Math.Clamp(e.GetPosition(this).X / Bounds.Width, 0, 1) * spectrum.Duration);
    }

    private static WriteableBitmap Paint(Spectrogram view)
    {
        int width = view.Intensity.GetLength(0), height = view.Intensity.GetLength(1);
        var result = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        var row = new int[width];
        using var buffer = result.Lock();
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = view.Intensity[x, height - 1 - y];
                row[x] = unchecked((int)0xff000000) | (Math.Max(0, i * 2 - 255) << 16) | (i << 8) | (16 + i * 3 / 4);
            }
            Marshal.Copy(row, 0, buffer.Address + y * buffer.RowBytes, width);
        }
        return result;
    }
}
