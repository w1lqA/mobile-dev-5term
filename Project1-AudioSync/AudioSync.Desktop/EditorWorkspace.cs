using System.Diagnostics;
using AudioSync.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace AudioSync.Desktop;

public sealed partial class MainWindow
{
    private static readonly IBrush PanelBrush = new SolidColorBrush(Color.Parse("#26313B"));
    private static readonly IBrush TextBrush = new SolidColorBrush(Color.Parse("#EDF4F7"));
    private static readonly IBrush MutedBrush = new SolidColorBrush(Color.Parse("#9FB1C1"));
    private readonly Stack<EditState> undo = new();
    private double? rangeIn, rangeOut;
    private TimeRange? AnalysisRange => rangeIn is double from && rangeOut is double to ? new(from, to) : null;
    private readonly List<CameraTile> cameras = [];
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly string dragPrefix = Guid.NewGuid().ToString("N") + "|";
    private CancellationTokenSource? previewCancellation;
    private Task previewTask = Task.CompletedTask;
    private ClipRow[] displayedMedia = [];
    private double playPosition;
    private double playOrigin;
    private double timelineStart;
    private double timelineEnd = 1;
    private float audioVolume = 0.7f;
    private readonly Stopwatch playClock = new();
    private bool playing;
    private bool changingPlayer;
    private ClipRow? enlarged;

    private void InitializeEditor()
    {
        TimelineView.Focusable = true;
        AddHandler(KeyDownEvent, (_, args) =>
        {
            if (ready && operation is null && HandleTimelineShortcut(args))
                args.Handled = true;
        }, RoutingStrategies.Tunnel);
        TimelineView.TrackSelected += index =>
        {
            TimelineView.Focus();
            ClipList.SelectedItem = clips[index];
            var row = clips[index];
            StatusText.Text = $"{row.Name} · {row.Details} · {row.Result} · {row.Status}".TrimEnd(' ', '·');
        };
        TimelineView.SeekRequested += Seek;
        TimelineView.TrackMoved += MoveTrack;
        TimelineView.TrackTrimmed += TrimTrack;
        TimelineView.RangeChanged += ChangeRange;
        TimelineView.TrackReordered += Reorder;
        TimelineScroll.SizeChanged += (_, _) => { if (ready) UpdateTimeline(); };
        DragDrop.AddDragOverHandler(MediaZone, DragOver);
        DragDrop.AddDragOverHandler(TimelineScroll, DragOver);
        DragDrop.AddDropHandler(MediaZone, DropFiles);
        DragDrop.AddDropHandler(TimelineScroll, DropFiles);
        timer.Tick += (_, _) => Tick();
        Closed += (_, _) =>
        {
            PausePlayback();
            StopDecoders();
            ReleaseCameras();
            ClearMedia();
        };
    }

    private bool IsEditorFocused() =>
        FocusManager?.GetFocusedElement() is not (TextBox or NumericUpDown or Slider or ComboBox);

    private bool IsOwnDrag(string? payload) => payload?.StartsWith(dragPrefix, StringComparison.Ordinal) == true;

    private void DragOver(object? sender, DragEventArgs args)
    {
        args.DragEffects = ready && operation is null &&
            (args.DataTransfer.Contains(DataFormat.File) ||
            (sender == TimelineScroll && IsOwnDrag(args.DataTransfer.TryGetText())))
            ? DragDropEffects.Copy : DragDropEffects.None;
        args.Handled = true;
    }

    private async void DropFiles(object? sender, DragEventArgs args)
    {
        if (!ready || operation is not null) return;
        var paths = args.DataTransfer.TryGetFiles()?.Select(item => item.TryGetLocalPath()).OfType<string>().ToArray();
        bool ontoTimeline = sender == TimelineScroll;
        if (paths is not { Length: > 0 } && ontoTimeline && args.DataTransfer.TryGetText() is string content && IsOwnDrag(content))
            paths = [content[dragPrefix.Length..]];
        if (paths is not { Length: > 0 }) return;

        args.Handled = true;
        args.DragEffects = DragDropEffects.Copy;
        var location = args.GetPosition(TimelineView);
        double time = location.X < 176 ? playPosition : TimelineView.TimeAt(location);
        await Run(token => ImportFiles(paths, ontoTimeline, time, token));
    }

    private async Task ImportFiles(IEnumerable<string> paths, bool addToTimeline, double time, CancellationToken token)
    {
        bool recorded = false;
        foreach (var path in paths.Where(File.Exists))
        {
            token.ThrowIfCancellationRequested();
            var row = media.FirstOrDefault(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
            if (row is null)
            {
                row = await ReadClip(path, token);
                media.Add(row);
                dirty = true;
            }

            if (!addToTimeline) continue;
            if (clips.Contains(row))
            {
                ClipList.SelectedItem = row;
                continue;
            }

            await LoadWave(row, token);
            if (!recorded)
            {
                SaveUndo();
                recorded = true;
            }
            row.AutoOffset = clips.Count == 0 ? 0 : Math.Round(Math.Clamp(time, -86400, 86400), 3);
            row.Adjustment = 0;
            row.Correlation = null;
            row.Confidence = null;
            row.Status = "";
            row.ManuallyPositioned = false;
            row.SourceIn = 0;
            row.SourceOut = null;
            clips.Add(row);
            reference ??= row;
            ClipList.SelectedItem = row;
            dirty = true;
        }

        StatusText.Text = $"Медиапул: {media.Count} · Дорожки: {clips.Count}.";
    }

    private void ClearMedia()
    {
        foreach (var row in media)
            row.Poster?.Dispose();
        media.Clear();
    }

    private void RebuildMedia()
    {
        if (displayedMedia.SequenceEqual(media)) return;
        displayedMedia = media.ToArray();
        MediaCards.Children.Clear();
        foreach (var row in media)
        {
            var image = new Image { Source = row.Poster, Stretch = Stretch.UniformToFill, Height = 62 };
            var filename = new TextBlock { Text = row.Name, Foreground = TextBrush, FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis };
            var label = new TextBlock { Text = row.Info?.Duration?.ToString(@"mm\:ss") ?? "Нет превью",
                Foreground = MutedBrush, FontFamily = "Consolas", FontSize = 11 };
            var add = new MenuItem { Header = "Добавить на таймлайн" };
            add.Click += async (_, _) => await Run(token => ImportFiles([row.Path], true, playPosition, token));
            var card = new Border
            {
                Width = 112, Padding = new Thickness(5), CornerRadius = new CornerRadius(5), Background = PanelBrush,
                Child = new StackPanel { Spacing = 3, Children = { image, filename, label } },
                ContextMenu = new ContextMenu { Items = { add } }
            };
            ToolTip.SetTip(card, $"{row.Name}\n{row.Details}");
            card.PointerPressed += async (_, args) =>
            {
                if (operation is not null || !args.GetCurrentPoint(card).Properties.IsLeftButtonPressed) return;
                var data = new DataTransfer();
                data.Add(DataTransferItem.CreateText(dragPrefix + row.Path));
                await DragDrop.DoDragDropAsync(args, data, DragDropEffects.Copy);
            };
            MediaCards.Children.Add(card);
        }
    }

    private void UpdateEditor()
    {
        RebuildMedia();
        MediaHint.Text = media.Count == 0 ? "Перетащите файлы сюда" : $"{media.Count} · Перенесите клипы на таймлайн";
        if (!cameras.Select(tile => tile.Row).SequenceEqual(clips))
            RebuildCameras();
        UpdateTimeline();
    }

    private void UpdateTimeline()
    {
        timelineStart = Math.Min(0, clips.Count == 0 ? 0 : clips.Min(row => row.VisibleStart));
        timelineEnd = Math.Max(timelineStart + 0.01, clips.Count == 0 ? 1 : clips.Max(row => row.VisibleEnd));
        var tracks = clips.Select(row => new TimelineTrack(row.Name, row.Status, row.Wave, row.Poster, row.VisibleStart,
            row.Duration, row.SourceIn, row.SourceDuration, row == reference, row == ClipList.SelectedItem)).ToArray();
        TimelineView.SetTracks(tracks, timelineStart, timelineEnd, Math.Max(720, TimelineScroll.Bounds.Width - 8), ZoomSlider.Value);
        playPosition = Math.Clamp(playPosition, timelineStart, timelineEnd);
        TimelineView.SetAnalysisRange(rangeIn, rangeOut);
        var text = AnalysisRange is TimeRange range ? $"{range.Start:0.000} → {range.End:0.000} с  ·  {range.Length:0.000} с"
            : rangeIn is double from ? $"In {from:0.000} с  ·  укажите Out"
            : rangeOut is double to ? $"Out {to:0.000} с  ·  укажите In" : "Весь таймлайн";
        RangeLabel.Text = text;
        InButton.IsEnabled = OutButton.IsEnabled = ready && clips.Count > 0 && operation is null;
        ClearRangeButton.IsEnabled = operation is null && (rangeIn is not null || rangeOut is not null);
        UpdateClock();
    }

    private void RebuildCameras()
    {
        StopDecoders();
        int oldAudioIndex = AudioSource.SelectedIndex;
        ClipRow? previousAudio = oldAudioIndex >= 2 && oldAudioIndex - 2 < cameras.Count
            ? cameras[oldAudioIndex - 2].Row : null;
        ReleaseCameras();
        PreviewGrid.Children.Clear();
        PreviewGrid.ColumnDefinitions.Clear();
        PreviewGrid.RowDefinitions.Clear();
        if (clips.Count == 0)
        {
            PreviewGrid.Children.Add(new TextBlock { Text = "Добавьте видео на таймлайн", Foreground = MutedBrush,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        }

        changingPlayer = true;
        AudioSource.ItemsSource = new[] { "Звук: авто", "Без звука" }.Concat(clips.Select((row, i) =>
            $"{i + 1} · {row.Name}" + (row.HasAudio ? "" : " (нет звука)"))).ToArray();
        AudioSource.SelectedIndex = oldAudioIndex == 1 ? 1
            : previousAudio is not null && clips.Contains(previousAudio) ? 2 + clips.IndexOf(previousAudio) : 0;
        changingPlayer = false;
        if (!clips.Contains(enlarged!)) enlarged = null;
        for (int i = 0; i < clips.Count; i++)
        {
            var row = clips[i];
            var image = new Image { Stretch = Stretch.Uniform };
            var unavailable = new TextBlock { Text = "Нет кадра", Foreground = MutedBrush,
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            var zoom = new Button { Content = "⤢", HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(4) };
            zoom.Click += (_, _) => { enlarged = enlarged == row ? null : row; LayoutCameras(); };
            var name = new TextBlock { Text = $"{i + 1}  {row.Name}", Foreground = TextBrush, FontSize = 11,
                Background = PanelBrush, Padding = new Thickness(7, 3), VerticalAlignment = VerticalAlignment.Bottom,
                TextTrimming = TextTrimming.CharacterEllipsis };
            var tile = new Grid { Background = Brushes.Black, ClipToBounds = true, Children = { image, unavailable, name, zoom } };
            PreviewGrid.Children.Add(tile);
            cameras.Add(new CameraTile(row, tile, image, unavailable));
        }
        LayoutCameras();
    }

    private void LayoutCameras()
    {
        PreviewGrid.RowDefinitions.Clear();
        PreviewGrid.ColumnDefinitions.Clear();
        int count = enlarged is null ? cameras.Count : 1;
        if (count == 0) return;
        int columns = count <= 2 ? count : count == 4 ? 2 : (int)Math.Ceiling(Math.Sqrt(count));
        int rows = (count + columns - 1) / columns;
        for (int row = 0; row < rows; row++) PreviewGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        for (int col = 0; col < columns; col++) PreviewGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        for (int i = 0; i < cameras.Count; i++)
        {
            var tile = cameras[i];
            tile.View.IsVisible = enlarged is null || tile.Row == enlarged;
            Grid.SetRow(tile.View, enlarged is null ? i / columns : 0);
            Grid.SetColumn(tile.View, enlarged is null ? i % columns : 0);
        }
    }

    private void ReleaseCameras()
    {
        foreach (var tile in cameras)
        {
            tile.Image.Source = null;
            tile.Surface.Dispose();
        }
        cameras.Clear();
    }

    private void MoveTrack(int index, double shift)
    {
        if (operation is not null || index == 0 || Math.Abs(shift) < 0.0005) return;
        PausePlayback();
        SaveUndo();
        var row = clips[index];
        row.Adjustment = Math.Clamp(row.Adjustment + Math.Round(shift, 3), -86400, 86400);
        row.ManuallyPositioned = true;
        row.Correlation = null;
        row.Confidence = null;
        row.Status = "Ручное позиционирование";
        dirty = true;
        Refresh();
        RestartPreview();
    }

    private void Reorder(int oldIndex, int newIndex)
    {
        if (operation is not null || oldIndex == newIndex) return;
        PausePlayback();
        SaveUndo();
        clips.Move(oldIndex, newIndex);
        Rebase(clips.FirstOrDefault());
        dirty = true;
        Refresh();
        RestartPreview();
    }

    private void SaveUndo() => undo.Push(new EditState(clips.Select(row => new ClipState(row, row.AutoOffset, row.Adjustment,
        row.Correlation, row.Confidence, row.Status, row.SourceIn, row.SourceOut, row.ManuallyPositioned)).ToArray(), rangeIn, rangeOut, playPosition));

    private void Undo(object? sender, RoutedEventArgs args)
    {
        if (operation is not null || !undo.TryPop(out var previous)) return;
        PausePlayback();
        clips.Clear();
        rangeIn = previous.In;
        rangeOut = previous.Out;
        playPosition = previous.Playhead;
        foreach (var state in previous.Clips)
        {
            state.Row.AutoOffset = state.AutoOffset;
            state.Row.Adjustment = state.Adjustment;
            state.Row.Correlation = state.Correlation;
            state.Row.Confidence = state.Confidence;
            state.Row.Status = state.Status;
            state.Row.SourceIn = state.SourceIn;
            state.Row.SourceOut = state.SourceOut;
            state.Row.ManuallyPositioned = state.ManuallyPositioned;
            clips.Add(state.Row);
        }
        reference = clips.FirstOrDefault();
        ClipList.SelectedItem = reference;
        dirty = true;
        Refresh();
        RestartPreview();
    }

    private void MarkIn(object? sender, RoutedEventArgs args) => SetMarker(true);
    private void MarkOut(object? sender, RoutedEventArgs args) => SetMarker(false);
    private void ClearRange(object? sender, RoutedEventArgs args) => ChangeRange(null, null);

    private void SetMarker(bool markIn)
    {
        if (clips.Count == 0) return;
        double? other = markIn ? rangeOut : rangeIn;
        ChangeRange(markIn ? playPosition : other, markIn ? other : playPosition);
    }

    private void ChangeRange(double? from, double? to)
    {
        if (!ready || operation is not null || clips.Count == 0) return;
        rangeIn = from is double start ? Math.Clamp(start, timelineStart, timelineEnd) : null;
        rangeOut = to is double end ? Math.Clamp(end, timelineStart, timelineEnd) : null;
        if (rangeIn is double left && rangeOut is double right)
        {
            if (left > right)
                (rangeIn, rangeOut) = (right, left);
            if (Math.Abs(right - left) < 0.001)
                rangeOut = null;
        }
        dirty = true;
        Refresh();
    }

    private bool HandleTimelineShortcut(KeyEventArgs args)
    {
        if (FocusManager?.GetFocusedElement() is TextBox or NumericUpDown or ComboBox || args.KeyModifiers.HasFlag(KeyModifiers.Control) ||
            args.KeyModifiers.HasFlag(KeyModifiers.Alt))
            return false;

        if (args.KeyModifiers == KeyModifiers.None)
        {
            if (args.PhysicalKey == PhysicalKey.I || args.Key == Key.I) { SetMarker(true); return true; }
            if (args.PhysicalKey == PhysicalKey.O || args.Key == Key.O) { SetMarker(false); return true; }
        }

        if (args.KeyModifiers == KeyModifiers.Shift &&
            args.PhysicalKey is PhysicalKey.BracketLeft or PhysicalKey.BracketRight &&
            ClipList.SelectedItem is ClipRow selected)
        {
            TrimTrack(clips.IndexOf(selected), args.PhysicalKey == PhysicalKey.BracketLeft, playPosition);
            return true;
        }
        return false;
    }

    private void TrimTrack(int index, bool left, double position)
    {
        if (operation is not null || index < 0 || index >= clips.Count) return;
        var row = clips[index];
        double fps = FrameRate.ParseOrDefault(row.Info?.VideoFrameRate).FramesPerSecond;
        double snapped = Math.Round((position - row.Position) * fps) / fps + row.Position;
        double minimum = Math.Min(1 / fps, row.SourceDuration);
        var trim = row.Timing.Trim(left, snapped, row.SourceDuration, minimum);
        if (Math.Abs(trim.SourceIn - row.SourceIn) < 0.00001 &&
            Math.Abs(trim.SourceOut - row.Timing.SourceOut) < 0.00001)
            return;

        PausePlayback();
        SaveUndo();
        row.SourceIn = trim.SourceIn;
        row.SourceOut = trim.SourceOut < row.SourceDuration ? trim.SourceOut : null;
        dirty = true;
        Refresh();
        RestartPreview();
        StatusText.Text = $"{row.Name} · обрезка {row.SourceIn:0.000} → {row.Timing.SourceOut:0.000} с в исходнике";
    }

    private void ZoomChanged(object? sender, RangeBaseValueChangedEventArgs args)
    {
        if (ready) UpdateTimeline();
    }

    private void SeekChanged(object? sender, RangeBaseValueChangedEventArgs args)
    {
        if (ready && !changingPlayer) Seek(args.NewValue);
    }

    private void VolumeChanged(object? sender, RangeBaseValueChangedEventArgs args)
    {
        Volatile.Write(ref audioVolume, (float)args.NewValue);
        if (ready) UpdateAudioLabel();
    }

    private void AudioChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (!ready || changingPlayer) return;
        UpdateAudioLabel();
        if (playing) RestartPreview();
    }

    private void GoStart(object? sender, RoutedEventArgs args) => Seek(timelineStart);
    private void GoEnd(object? sender, RoutedEventArgs args) => Seek(timelineEnd);
    private void Back(object? sender, RoutedEventArgs args) => Seek(playPosition - 5);
    private void Forward(object? sender, RoutedEventArgs args) => Seek(playPosition + 5);

    private void PreviousFrame(object? sender, RoutedEventArgs args) => StepFrame(-1);
    private void NextFrame(object? sender, RoutedEventArgs args) => StepFrame(1);

    private void StepFrame(int direction)
    {
        PausePlayback();
        Seek(playPosition + direction / FrameRate.ParseOrDefault(reference?.Info?.VideoFrameRate).FramesPerSecond);
    }

    private void Seek(double position)
    {
        if (operation is not null) return;
        playPosition = Math.Clamp(position, timelineStart, timelineEnd);
        UpdateClock();
        RestartPreview(debounce: true);
    }

    private void TogglePlay(object? sender, RoutedEventArgs args)
    {
        if (!ready || operation is not null || clips.Count == 0) return;
        if (playing) PausePlayback();
        else
        {
            if (playPosition >= timelineEnd - 0.001) playPosition = timelineStart;
            playing = true;
            PlayButton.Content = "Пауза";
            timer.Start();
        }
        RestartPreview();
    }

    private void PausePlayback()
    {
        playing = false;
        playClock.Stop();
        timer.Stop();
        PlayButton.Content = "Пуск";
    }

    private void Tick()
    {
        if (!playing) return;
        playPosition = Math.Min(timelineEnd, playOrigin + playClock.Elapsed.TotalSeconds);
        UpdateClock();
        if (playPosition >= timelineEnd)
        {
            PausePlayback();
            StopDecoders();
        }
    }

    private void UpdateClock()
    {
        changingPlayer = true;
        try
        {
            SeekSlider.Minimum = Math.Min(timelineStart, SeekSlider.Maximum);
            SeekSlider.Maximum = timelineEnd;
            SeekSlider.Minimum = timelineStart;
            SeekSlider.Value = playPosition;
        }
        finally { changingPlayer = false; }

        TimelineView.SetPosition(playPosition);
        UpdateAudioLabel();
        TimeText.Text = (playPosition < 0 ? "−" : "") + TimeSpan.FromSeconds(Math.Abs(playPosition)).ToString(@"hh\:mm\:ss\.fff");
        foreach (var tile in cameras)
        {
            bool available = playPosition >= tile.Row.VisibleStart && playPosition < tile.Row.VisibleEnd;
            tile.Image.IsVisible = available && tile.Image.Source is not null;
            tile.Unavailable.IsVisible = !tile.Image.IsVisible;
        }
    }

    private void RestartPreview(bool debounce = false)
    {
        StopDecoders();
        if (!ready || operation is not null || cameras.Count == 0) return;
        playOrigin = playPosition;
        playClock.Reset();
        var source = new CancellationTokenSource();
        previewCancellation = source;
        var token = source.Token;
        double origin = playOrigin;
        bool run = playing;
        var snapshot = cameras.ToArray();
        int audio = AudioSource.SelectedIndex;
        previewTask = RenderPreview(snapshot, origin, run, audio, debounce, token);
    }

    private async Task RenderPreview(CameraTile[] tiles, double origin, bool run, int audio, bool debounce, CancellationToken token)
    {
        try
        {
            if (debounce) await Task.Delay(95, token);
            token.ThrowIfCancellationRequested();
            if (run)
            {
                playOrigin = origin;
                playClock.Restart();
            }
            long start = Stopwatch.GetTimestamp();
            var tasks = tiles.Select(tile => DecodeCamera(tile, origin, run, start, token)).ToList();
            if (run)
                tasks.Add(Task.Run(() => PlayTimelineAudio(tiles, origin, start, audio, token), token));
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsFileError(error) || error is NAudio.MmException)
        {
            if (!token.IsCancellationRequested)
                StatusText.Text = $"Предпросмотр: {error.Message}";
        }
    }

    private static ClipRow? AudibleRow(IReadOnlyList<CameraTile> tiles, int selection, double position)
    {
        if (selection == 1) return null;
        bool Active(CameraTile tile) => tile.Row.HasAudio && position >= tile.Row.VisibleStart && position < tile.Row.VisibleEnd;
        if (selection >= 2 && selection - 2 < tiles.Count)
            return Active(tiles[selection - 2]) ? tiles[selection - 2].Row : null;
        return tiles.FirstOrDefault(Active)?.Row;
    }

    private void UpdateAudioLabel()
    {
        if (AudioSource.SelectedIndex == 1 || Volatile.Read(ref audioVolume) <= 0)
            AudioIndicator.Text = "Звук выключен";
        else
            AudioIndicator.Text = AudibleRow(cameras, AudioSource.SelectedIndex, playPosition) is { } row
                ? $"Слышно: {row.Name}" : "На курсоре нет звука";
    }

    private async Task PlayTimelineAudio(CameraTile[] tiles, double origin, long started, int selection, CancellationToken token)
    {
        if (selection == 1) return;
        double[] edges = tiles.Where(tile => tile.Row.HasAudio)
            .SelectMany(tile => new[] { tile.Row.VisibleStart, tile.Row.VisibleEnd })
            .Where(time => time > origin).Append(origin).Distinct().Order().ToArray();
        for (int i = 0; i + 1 < edges.Length;)
        {
            double begin = edges[i];
            var source = AudibleRow(tiles, selection, begin);
            int next = i + 1;
            while (next + 1 < edges.Length && AudibleRow(tiles, selection, edges[next]) == source)
                next++;

            double end = edges[next];
            i = next;
            if (source is null) continue;
            double wait = begin - origin - Stopwatch.GetElapsedTime(started).TotalSeconds;
            if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait), token).ConfigureAwait(false);
            double actual = Math.Max(begin, origin + Stopwatch.GetElapsedTime(started).TotalSeconds);
            if (end - actual <= 0.025) continue;
            await PreviewDecoder.PlayAudio(source.Path, Math.Max(source.SourceIn, actual - source.Position), 0,
                end - actual, () => Volatile.Read(ref audioVolume), token).ConfigureAwait(false);
        }
    }

    private Task DecodeCamera(CameraTile tile, double origin, bool run, long started, CancellationToken token)
    {
        var row = tile.Row;
        double local = origin - row.VisibleStart;
        if (row.Info?.Width is null || local >= row.Duration || (local < 0 && !run))
        {
            tile.Image.Source = null;
            return Task.CompletedTask;
        }

        return Task.Run(() => PreviewDecoder.ReadVideo(row.Path, row.SourceIn + Math.Max(0, local), !run, async (index, frame) =>
        {
            if (run)
            {
                double target = Math.Max(0, -local) + (double)index / PreviewDecoder.FramesPerSecond;
                double delay = target - Stopwatch.GetElapsedTime(started).TotalSeconds;
                if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), token).ConfigureAwait(false);
                else if (index > 0 && delay < -0.15) return;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested) return;
                PreviewDecoder.Paint(tile.Surface, frame);
                tile.Image.Source = tile.Surface;
                tile.Image.InvalidateVisual();
                tile.Image.IsVisible = true;
                tile.Unavailable.IsVisible = false;
            });
        }, token, row.Duration - Math.Max(0, local)), token);
    }

    private async void StopDecoders()
    {
        if (previewCancellation is not { } source) return;
        previewCancellation = null;
        var task = previewTask;
        source.Cancel();
        try { await task; }
        finally { source.Dispose(); }
    }

    private sealed record EditState(ClipState[] Clips, double? In, double? Out, double Playhead);
    private sealed record ClipState(ClipRow Row, double? AutoOffset, double Adjustment, double? Correlation, double? Confidence,
        string Status, double SourceIn, double? SourceOut, bool ManuallyPositioned);
    private sealed record CameraTile(ClipRow Row, Grid View, Image Image, TextBlock Unavailable)
    {
        public WriteableBitmap Surface { get; } = PreviewDecoder.CreateSurface();
    }
}
