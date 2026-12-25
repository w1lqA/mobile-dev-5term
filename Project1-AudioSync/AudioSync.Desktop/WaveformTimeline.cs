using System.Globalization;
using AudioSync.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace AudioSync.Desktop;

public sealed record TimelineTrack(string Name, string Status, Waveform Wave, Bitmap? Poster,
    double Offset, double Duration, double SourceIn, double SourceDuration, bool Reference, bool Selected);

public sealed class WaveformTimeline : Control
{
    private static readonly IBrush Ink = new SolidColorBrush(Color.Parse("#DBE6EC"));
    private static readonly IBrush Muted = new SolidColorBrush(Color.Parse("#9AABB9"));
    private static readonly IBrush Background = new SolidColorBrush(Color.Parse("#161D25"));
    private static readonly IBrush Header = new SolidColorBrush(Color.Parse("#202A34"));
    private static readonly IBrush ClipFill = new SolidColorBrush(Color.Parse("#234758"));
    private static readonly IBrush Active = new SolidColorBrush(Color.Parse("#2B655F"));
    private static readonly IPen Lines = new Pen(new SolidColorBrush(Color.Parse("#34414D")));
    private static readonly IPen WavePen = new Pen(new SolidColorBrush(Color.Parse("#9ACDE3")));
    private static readonly IPen PlayheadPen = new Pen(new SolidColorBrush(Color.Parse("#F8AF88")), 2);
    private IReadOnlyList<TimelineTrack> tracks = [];
    private const int Top = 30;
    private const int RowHeight = 59;
    private const int Sidebar = 176;
    private int pressed = -1;
    private Point press;
    private enum Gesture { None, Move, Reorder, TrimStart, TrimEnd }
    private Gesture gesture;
    private static readonly IPen TrimHandlePen = new Pen(new SolidColorBrush(Color.Parse("#67D2BF")), 1.5);
    private bool moved;
    private double dragDelta;
    private double start;
    private double end = 1;
    private double position;
    private double Scale => Math.Max(1, Bounds.Width - Sidebar - 12) / Math.Max(0.001, end - start);

    public event Action<double>? SeekRequested;
    public event Action<int>? TrackSelected;
    public event Action<int, double>? TrackMoved;
    public event Action<int, int>? TrackReordered;
    public event Action<int, bool, double>? TrackTrimmed;
    public double TimeAt(Point point) => start + (point.X - Sidebar) / Scale;
    private double X(double time) => Sidebar + (time - start) * Scale;

    public void SetTracks(IReadOnlyList<TimelineTrack> value, double minimum, double maximum, double width, double zoom)
    {
        tracks = value;
        start = minimum;
        end = maximum;
        Width = Sidebar + Math.Max(100, width - Sidebar) * zoom;
        Height = Top + RowHeight * tracks.Count + 12;
        InvalidateVisual();
    }

    public void SetPosition(double value)
    {
        position = value;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Background, new Rect(Bounds.Size));
        context.FillRectangle(Header, new Rect(0, 0, Sidebar, Bounds.Height));
        Label(context, "Дорожки", Ink, 12, 8);
        if (tracks.Count == 0)
        {
            Label(context, "Перетащите видео на таймлайн", Muted, Sidebar + 16, 51);
            return;
        }

        double step = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(0.001, 92 / Scale))));
        while (step * Scale < 65) step *= 2;
        for (double tick = Math.Ceiling(start / step) * step; tick <= end; tick += step)
        {
            double x = X(tick);
            context.DrawLine(Lines, new Point(x, Top - 6), new Point(x, Bounds.Height));
            Label(context, tick.ToString("0.###", CultureInfo.CurrentCulture) + " с", Muted, x + 3, 5);
        }

        for (int i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            double y = Top + i * RowHeight;
            context.DrawLine(Lines, new Point(0, y), new Point(Bounds.Width, y));
            Label(context, $"{i + 1}  {Fit(track.Name, 20)}", Ink, 10, y + 9);
            string description = track.Reference ? "Эталон" : $"{track.Offset:+0.000;-0.000;0.000} с";
            if (!track.Reference && track.Status.Contains("позиция сохранена", StringComparison.Ordinal))
                description += " · проверьте";
            Label(context, description, Muted, 10, y + 31);
            double offset = track.Offset;
            double duration = track.Duration;
            double sourceIn = track.SourceIn;
            if (pressed == i)
            {
                if (gesture == Gesture.Move) offset += dragDelta;
                if (gesture == Gesture.TrimStart)
                {
                    offset += dragDelta;
                    sourceIn += dragDelta;
                    duration -= dragDelta;
                }
                if (gesture == Gesture.TrimEnd) duration += dragDelta;
            }
            double x = X(offset);
            double width = Math.Max(4, duration * Scale);
            using (context.PushClip(new Rect(Sidebar, y, Math.Max(1, Bounds.Width - Sidebar), RowHeight)))
            {
                context.DrawRectangle(track.Selected ? Active : ClipFill, Lines, new Rect(x, y + 4, width, RowHeight - 8), 4, 4);
                if (track.Selected && width >= 18)
                {
                    context.DrawLine(TrimHandlePen, new Point(x + 3, y + 13), new Point(x + 3, y + RowHeight - 13));
                    context.DrawLine(TrimHandlePen, new Point(x + width - 3, y + 13), new Point(x + width - 3, y + RowHeight - 13));
                }
                using (context.PushClip(new Rect(x + 2, y + 5, Math.Max(1, width - 4), RowHeight - 10)))
                {
                    if (track.Poster is { } poster)
                        context.DrawImage(poster, new Rect(x + 4, y + 7, 45, 25));
                    Label(context, track.Name, Ink, x + (track.Poster is null ? 6 : 54), y + 10);
                    var peaks = track.Wave.Peaks;
                    double peakLevel = 0;
                    for (int point = 0; point < peaks.Length; point++)
                    {
                        double sourceTime = (point + 0.5) * track.Wave.Seconds / peaks.Length;
                        if (sourceTime >= sourceIn && sourceTime <= sourceIn + duration)
                            peakLevel = Math.Max(peakLevel, Math.Max(-peaks[point].Min, peaks[point].Max));
                    }
                    double gain = 11 / Math.Max(0.025, peakLevel);
                    if (peaks.Length == 0 && width > 110)
                        Label(context, "Нет звуковой волны", Muted, x + 7, y + 32);
                    else
                        context.DrawLine(Lines, new Point(x + 2, y + 41), new Point(x + width - 2, y + 41));
                    for (int point = 0; point < peaks.Length; point++)
                    {
                        double sampleTime = (point + 0.5) * track.Wave.Seconds / peaks.Length;
                        if (sampleTime < sourceIn || sampleTime > sourceIn + duration) continue;
                        double px = x + (sampleTime - sourceIn) * Scale;
                        context.DrawLine(WavePen, new Point(px, y + 41 - peaks[point].Max * gain),
                            new Point(px, y + 41 - peaks[point].Min * gain));
                    }
                }
            }
        }

        double cursor = X(position);
        context.DrawLine(PlayheadPen, new Point(cursor, 1), new Point(cursor, Bounds.Height));
        if (moved && pressed >= 0)
        {
            var track = tracks[pressed];
            if (gesture == Gesture.Reorder)
            {
                double lineY = Top + Math.Clamp((int)((press.Y - Top + dragDelta) / RowHeight), 0, tracks.Count - 1) * RowHeight;
                context.DrawLine(PlayheadPen, new Point(0, lineY), new Point(Sidebar, lineY));
            }
            else if (gesture == Gesture.Move)
                Label(context, $"{track.Offset + dragDelta:+0.000;-0.000;0.000} с", Ink,
                    Math.Clamp(X(track.Offset + dragDelta) + 5, Sidebar, Math.Max(Sidebar, Bounds.Width - 70)), 3);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        press = e.GetPosition(this);
        int row = press.Y < Top ? -1 : (int)((press.Y - Top) / RowHeight);
        if (row < 0 || row >= tracks.Count)
        {
            if (press.X >= Sidebar) SeekRequested?.Invoke(TimeAt(press));
            return;
        }

        TrackSelected?.Invoke(row);
        var track = tracks[row];
        double left = X(track.Offset), right = X(track.Offset + track.Duration);
        double handle = Math.Min(8, (right - left) / 3);
        if (press.X < Sidebar)
            gesture = Gesture.Reorder;
        else if (Math.Abs(press.X - left) <= handle)
            gesture = Gesture.TrimStart;
        else if (Math.Abs(press.X - right) <= handle)
            gesture = Gesture.TrimEnd;
        else if (press.X >= left && press.X <= right)
            gesture = Gesture.Move;
        else
        {
            SeekRequested?.Invoke(TimeAt(press));
            return;
        }

        pressed = row;
        BeginCapture(e);
    }

    private void BeginCapture(PointerPressedEventArgs e)
    {
        moved = false;
        dragDelta = 0;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (gesture == Gesture.None) return;
        var point = e.GetPosition(this);
        moved |= Math.Abs(point.X - press.X) + Math.Abs(point.Y - press.Y) > 4;
        if (!moved) return;

            var track = tracks[pressed];
            double shift = (point.X - press.X) / Scale;
            double margin = Math.Min(0.01, track.Duration);
            dragDelta = gesture switch
            {
                Gesture.Reorder => point.Y - press.Y,
                Gesture.TrimStart => Math.Clamp(shift, -track.SourceIn, track.Duration - margin),
                Gesture.TrimEnd => Math.Clamp(shift, margin - track.Duration, Math.Max(0, track.SourceDuration - track.SourceIn - track.Duration)),
                Gesture.Move when !track.Reference => shift,
                _ => 0
            };

        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (gesture == Gesture.None) return;
        int index = pressed;
        var action = gesture;
        var location = e.GetPosition(this);
        double shift = dragDelta;
        bool dragged = moved;
        ResetGesture();
        e.Pointer.Capture(null);

        if (!dragged)
        {
            if (action != Gesture.Reorder) SeekRequested?.Invoke(TimeAt(location));
        }
        else if (action == Gesture.Reorder)
            TrackReordered?.Invoke(index, Math.Clamp((int)((location.Y - Top) / RowHeight), 0, tracks.Count - 1));
        else if (action is Gesture.TrimStart or Gesture.TrimEnd)
        {
            var track = tracks[index];
            bool left = action == Gesture.TrimStart;
            TrackTrimmed?.Invoke(index, left, track.Offset + (left ? 0 : track.Duration) + shift);
        }
        else if (!tracks[index].Reference)
            TrackMoved?.Invoke(index, shift);

        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        ResetGesture();
        InvalidateVisual();
        base.OnPointerCaptureLost(e);
    }

    private void ResetGesture()
    {
        pressed = -1;
        gesture = Gesture.None;
        moved = false;
        dragDelta = 0;
    }

    private static string Fit(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";

    private static void Label(DrawingContext context, string label, IBrush brush, double x, double y) =>
        context.DrawText(new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            Typeface.Default, 12, brush), new Point(x, y));
}
