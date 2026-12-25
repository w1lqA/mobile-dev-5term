using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using AudioSync.Core;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;

namespace AudioSync.Desktop;

public sealed partial class MainWindow : Window
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioSync", "settings.json");
    private static readonly FilePickerFileType ProjectType = new("Проект AudioSync") { Patterns = ["*.audiosync.json"] };
    private readonly ObservableCollection<ClipRow> clips = [];
    private readonly List<ClipRow> media = [];
    private readonly FfprobeMediaInfoProvider mediaInfo = new();
    private readonly FfmpegAudioExtractor extractor = new();
    private readonly TimelineAlignment alignment = new();
    private readonly SemaphoreSlim settingsWrite = new(1);
    private CancellationTokenSource? operation;
    private ClipRow? reference;
    private string? projectPath;
    private bool ready;
    private bool dirty;
    private bool allowClose;

    public MainWindow()
    {
        InitializeComponent();
        ClipList.ItemsSource = clips;
        InitializeEditor();
        Opened += async (_, _) => await LoadSettings();
        Closing += VerifyClose;
    }

    private AnalysisOptions Analysis => new(ModeBox.SelectedIndex == 1 ? SyncMode.Precise : SyncMode.Fast,
        (int)(RangeBox.Value ?? 60));

    private async Task LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var settings = await ProjectFiles.ReadAsync<UserSettings>(SettingsPath);
                if (settings.Analysis is null) throw new InvalidDataException("Параметры анализа отсутствуют.");
                settings.Analysis.Validate();
                ApplyAnalysis(settings.Analysis);
            }
        }
        catch (Exception error) when (IsFileError(error))
        {
            StatusText.Text = $"Настройки не загружены: {error.Message}";
        }

        ready = true;
        Refresh();
    }

    private async void SettingsChanged(object? sender, RoutedEventArgs args)
    {
        if (!ready || operation is not null)
            return;

        if (clips.Count > 0)
            dirty = true;

        var settings = new UserSettings(true, Analysis);
        await settingsWrite.WaitAsync();
        try { await ProjectFiles.SaveAsync(SettingsPath, settings); }
        catch (Exception error) when (IsFileError(error)) { StatusText.Text = error.Message; }
        finally { settingsWrite.Release(); }
    }

    private void ApplyAnalysis(AnalysisOptions options)
    {
        ModeBox.SelectedIndex = options.Mode == SyncMode.Precise ? 1 : 0;
        RangeBox.Value = options.MaxOffsetSeconds;
    }

    private async void AddFiles(object? sender, RoutedEventArgs args) => await Run(async token =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Выберите записи одного события",
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Видео и аудио")
            {
                Patterns = ["*.mp4", "*.mkv", "*.mov", "*.avi", "*.webm", "*.wav", "*.m4a", "*.flac"]
            }, FilePickerFileTypes.All]
        });
        await ImportFiles(files.Select(file => file.TryGetLocalPath()).OfType<string>(), false, 0, token);
    });

    private async Task<ClipRow> ReadClip(string path, CancellationToken token)
    {
        StatusText.Text = $"Чтение {Path.GetFileName(path)}…";
        var row = new ClipRow(path);
        if (!File.Exists(path))
        {
            row.Details = "Исходный файл отсутствует";
            return row;
        }

        try
        {
            var info = await mediaInfo.ReadAsync(path, token);
            row.Info = info;
            var duration = info.Duration?.ToString(@"hh\:mm\:ss") ?? "длительность неизвестна";
            var resolution = info.Width is int width ? $" · {width} × {info.Height}" : "";
            row.HasAudio = info.HasAudio;
            row.Details = $"{duration}{resolution} · {(info.HasAudio ? "есть звук" : "нет звука")}";
            if (info.Width is not null)
                row.Poster = await PreviewDecoder.PosterAsync(path, Math.Min(1, (info.Duration?.TotalSeconds ?? 0) / 4), token);
        }
        catch (Exception error) when (IsFileError(error))
        {
            row.Details = error.Message;
        }

        return row;
    }

    private async Task LoadWave(ClipRow row, CancellationToken token)
    {
        if (!row.HasAudio || row.Wave.Peaks.Length > 0)
            return;

        try
        {
            var audio = await extractor.ExtractAsync(row.Path, sampleRate: 4000, cancellationToken: token);
            row.Wave = await Task.Run(() => Waveform.Create(audio, cancellationToken: token), token);
        }
        catch (Exception error) when (IsFileError(error)) { row.Details = error.Message; }
    }

    private async void Synchronize(object? sender, RoutedEventArgs args) => await SynchronizeClips(false);

    private async void SynchronizeWide(object? sender, RoutedEventArgs args) => await SynchronizeClips(true);

    private Task SynchronizeClips(bool wide) => Run(async token =>
    {
        if (reference is not { HasAudio: true } anchor)
            return;

        if ((rangeIn is null) != (rangeOut is null))
        {
            StatusText.Text = "Задайте обе границы I/O или очистите выделение.";
            return;
        }

        var range = AnalysisRange;
        if (range is TimeRange selected && selected.Intersect(anchor.Timing.Visible).Length < 1.5)
        {
            StatusText.Text = "Отметьте хотя бы 1,5 секунды общего звука на верхней дорожке.";
            return;
        }

        var options = Analysis;
        ResetAnalysis();
        var candidates = clips.Where(clip => clip != anchor && clip.HasAudio).ToArray();
        bool undoSaved = false;
        int matched = 0;
        for (int i = 0; i < candidates.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var clip = candidates[i];
            var trace = StartAnalysis(anchor, clip);
            var progress = new Progress<AnalysisProgress>(update => ReceiveAnalysis(trace, update));
            bool local = !wide && (clip.ManuallyPositioned || clip.Confidence is not null || clip.Correlation is not null);
            StatusText.Text = $"{(local ? "Локальное уточнение" : "Поиск")} {i + 1} из {candidates.Length} · {clip.Name}";
            try
            {
                double position = clip.Position;
                var result = await alignment.MatchAsync(anchor.Path, anchor.Timing, clip.Path, clip.Timing,
                    range, local ? position : 0, local ? Math.Min(2, options.MaxOffsetSeconds) : options.MaxOffsetSeconds,
                    options, token, searchWholeClip: !local && range is not null, progress: progress);
                if (!undoSaved) { SaveUndo(); undoSaved = true; }
                if (result.SourceZero is double found)
                {
                    double correction = found - position;
                    clip.AutoOffset = found;
                    clip.Adjustment = 0;
                    clip.Correlation = null;
                    clip.Confidence = result.Confidence;
                    clip.Status = Math.Abs(correction) < 0.0005 ? "Уже синхронизирован"
                        : local ? $"Уточнено на {correction * 1000:+0;-0} мс" : "Синхронизирован";
                    if (result is { ReferenceMatchStart: double at, CandidateMatchStart: double sourceAt, MatchLength: double length })
                        clip.Status += $" · общий звук {length:0.0} с (эталон {at:0.00} с, в файле {sourceAt:0.00} с)";
                    matched++;
                }
                else
                {
                    clip.Status = result.Status switch
                    {
                        AlignmentStatus.NoOverlap => "Недостаточно общего звука в диапазоне · позиция сохранена",
                        AlignmentStatus.Ambiguous => "Совпадение неоднозначно · позиция сохранена",
                        _ => "Совпадение не найдено · позиция сохранена"
                    };
                }
            }
            catch (Exception error) when (IsFileError(error))
            {
                if (!undoSaved) { SaveUndo(); undoSaved = true; }
                clip.Status = error.Message + " · позиция сохранена";
            }

            ReceiveAnalysis(trace, new(clip.Status));
            dirty = true;
            Refresh();
        }

        StatusText.Text = $"Совпадений: {matched} из {candidates.Length} · без изменения: {candidates.Length - matched}. " +
            (matched == 0 && !wide ? "Выберите общий фрагмент I/O и попробуйте широкий поиск." : matched < candidates.Length ? "Выберите дорожку для подробностей." : "");
    });

    private void Rebase(ClipRow? next)
    {
        if (next == reference)
            return;

        double oldOrigin = next?.Position ?? 0;
        if (oldOrigin != 0)
            foreach (var clip in clips)
                clip.AutoOffset = (clip.AutoOffset ?? 0) - oldOrigin;

        reference = next;
        playPosition -= oldOrigin;
        rangeIn -= oldOrigin;
        rangeOut -= oldOrigin;
    }

    private void RemoveClip(object? sender, RoutedEventArgs args)
    {
        if (operation is not null || ClipList.SelectedItem is not ClipRow selected)
            return;

        PausePlayback();
        SaveUndo();
        clips.Remove(selected);
        Rebase(clips.FirstOrDefault());
        dirty = true;
        Refresh();
        RestartPreview();
    }

    private void SelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (ready)
            Refresh();
    }

    private async void NewProject(object? sender, RoutedEventArgs args)
    {
        if (operation is not null || !await ConfirmDiscard())
            return;

        ResetAnalysis();
        ClearMedia();
        clips.Clear();
        undo.Clear();
        playPosition = 0;
        rangeIn = rangeOut = null;
        reference = null;
        projectPath = null;
        dirty = false;
        StatusText.Text = "Перенесите клипы из медиапула на таймлайн.";
        Refresh();
        RestartPreview();
    }

    private async void OpenProject(object? sender, RoutedEventArgs args)
    {
        if (operation is not null || !await ConfirmDiscard())
            return;

        await Run(async token =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                { Title = "Открыть проект AudioSync", FileTypeFilter = [ProjectType] });
            if (files.FirstOrDefault()?.TryGetLocalPath() is not string path)
                return;

            await LoadProject(path, token);
        });
    }

    private async Task LoadProject(string path, CancellationToken token)
    {
        var project = await ProjectFiles.LoadAsync(path);
        var loadedMedia = new List<ClipRow>();
        var loaded = new List<ClipRow>();
        try
        {
            foreach (string source in (project.MediaPool ?? []).Concat(project.Clips.Select(row => row.Path))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                loadedMedia.Add(await ReadClip(source, token));
            }
            foreach (var saved in project.Clips)
            {
                token.ThrowIfCancellationRequested();
                var row = loadedMedia.First(item => string.Equals(item.Path, saved.Path, StringComparison.OrdinalIgnoreCase));
                row.AutoOffset = saved.AutoOffset;
                row.Adjustment = saved.Adjustment;
                row.Correlation = saved.Correlation;
                row.Confidence = saved.Confidence;
                row.Status = saved.Status ?? "";
                row.StoredSourceDuration = saved.SourceDuration;
                row.SourceIn = saved.SourceIn;
                row.SourceOut = saved.SourceOut;
                row.ManuallyPositioned = saved.ManuallyPositioned || saved.Adjustment != 0;
                await LoadWave(row, token);
                loaded.Add(row);
            }
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            foreach (var row in loadedMedia) row.Poster?.Dispose();
            throw;
        }

        ResetAnalysis();
        ClearMedia();
        undo.Clear();
        clips.Clear();
        media.AddRange(loadedMedia);
        var anchor = loaded.FirstOrDefault(row => row.Path == project.ReferencePath);
        if (anchor is not null) { loaded.Remove(anchor); loaded.Insert(0, anchor); }
        foreach (var row in loaded)
            clips.Add(row);
        reference = null;
        playPosition = 0;
        Rebase(clips.FirstOrDefault());
        rangeIn = project.RangeIn;
        rangeOut = project.RangeOut;
        ClipList.SelectedItem = reference;
        ApplyAnalysis(project.Analysis);
        projectPath = path;
        dirty = false;
        StatusText.Text = $"Проект открыт · отсутствует файлов: {loaded.Count(row => !File.Exists(row.Path))}.";
    }

    private async void SaveProject(object? sender, RoutedEventArgs args) => await Save(false);

    private Task Save(bool saveAs) => Run(async _ =>
    {
        string? path = projectPath;
        if (saveAs || path is null)
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Сохранить проект AudioSync", SuggestedFileName = "project.audiosync.json",
                FileTypeChoices = [ProjectType], DefaultExtension = "json", ShowOverwritePrompt = true
            });
            path = file?.TryGetLocalPath();
        }

        if (path is null)
            return;
        await WriteProject(path);
        projectPath = path;
        dirty = false;
        StatusText.Text = $"Сохранено в {Path.GetFileName(path)}.";
    });

    private Task WriteProject(string path) => ProjectFiles.SaveAsync(path,
        new SyncProject(4, Path.GetFileNameWithoutExtension(path), reference?.Path, Analysis, Snapshots(),
            media.Select(row => row.Path).ToArray(), rangeIn, rangeOut));

    private async void Export(object? sender, RoutedEventArgs args) => await Run(async _ =>
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Экспорт синхронизации", SuggestedFileName = "AudioSync.fcpxml", DefaultExtension = "fcpxml",
            ShowOverwritePrompt = true, FileTypeChoices =
            [
                new FilePickerFileType("Таймлайн для DaVinci Resolve") { Patterns = ["*.fcpxml"] },
                new FilePickerFileType("JSON") { Patterns = ["*.json"] },
                new FilePickerFileType("CSV") { Patterns = ["*.csv"] }
            ]
        });
        if (file?.TryGetLocalPath() is not string path)
            return;

        if (Path.GetExtension(path).Equals(".fcpxml", StringComparison.OrdinalIgnoreCase))
        {
            var videos = clips.Where(row => row.Info?.Width is not null && File.Exists(row.Path))
                .Select(row => new ResolveClip(row.Path, row.VisibleStart, row.Info!, row.SourceIn, row.SourceOut)).ToArray();
            if (videos.Length != clips.Count)
                throw new InvalidDataException("Для FCPXML нужны доступные видеофайлы на каждой дорожке.");
            await ResolveTimeline.ExportAsync(path, videos);
        }
        else
            await ProjectFiles.ExportAsync(path, Snapshots());

        StatusText.Text = $"Результаты экспортированы в {Path.GetFileName(path)}.";
    });

    private SavedClip[] Snapshots() => clips.Select(clip => clip == reference
        ? clip.Snapshot() with { AutoOffset = 0, Adjustment = 0, Correlation = null, Confidence = null, Status = "Эталон" }
        : clip.Snapshot()).ToArray();

    private async Task<bool> ConfirmDiscard()
    {
        if (!dirty)
            return true;

        return await Dialog("Несохранённые изменения", "Сохраните проект, чтобы вернуться к изменениям. Продолжить без сохранения?",
            "Продолжить без сохранения");
    }

    private async void VerifyClose(object? sender, WindowClosingEventArgs args)
    {
        if (allowClose || (!dirty && operation is null))
            return;

        args.Cancel = true;
        if (operation is not null)
        {
            operation.Cancel();
            return;
        }

        if (await ConfirmDiscard())
        {
            allowClose = true;
            Close();
        }
    }

    private async void ShowHelp(object? sender, RoutedEventArgs args) => await Dialog("Справка AudioSync",
        """
        Перенесите записи из медиапула на таймлайн. Верхняя дорожка задаёт ноль.
        После синхронизации положительное смещение означает более позднее начало.
        I и O или протяжка по линейке выделяют область анализа. После ручного сдвига поиск уточняет позицию вблизи неё.
        Перетащите край клипа или нажмите Shift+[ / Shift+] для обрезки до курсора.
        Для ручной поправки потяните клип влево или вправо. Для смены порядка перетащите заголовок дорожки.
        Режимы используют SoundFingerprinting. Плотный поиск извлекает отпечатки чаще и может занять больше времени.
        Нужно не менее секунды общего звука. Повторяющийся звук и длинные записи могут мешать совпадению.
        
        Ctrl+N · новый проект
        Ctrl+O · открыть
        Ctrl+S · сохранить
        Ctrl+Shift+S · сохранить как
        Ctrl+I · добавить файлы
        Ctrl+Enter · синхронизировать
        Delete · удалить выделенную дорожку
        Пробел · пуск / пауза, ← и → · шаг кадра в режиме паузы
        Ctrl+Z · отменить правку таймлайна
        Esc · отменить обработку
        F1 · открыть эту справку
        
        CLI: dotnet run --project AudioSync.Cli -- --help
        sync [--mode fast|precise] [--max-offset N] [--output file.json|file.csv|file.fcpxml] <reference> <clip> [...]
        info <file> · сведения о медиа; probe <file> · параметры PCM
        """);

    private async Task<bool> Dialog(string title, string message, string? action = null)
    {
        var dialog = new Window
        {
            Title = title, Width = 580, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, MaxHeight = 660
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var close = new Button { Content = action is null ? "Закрыть" : "Отмена", IsCancel = true };
        close.Click += (_, _) => dialog.Close(false);
        buttons.Children.Add(close);
        if (action is not null)
        {
            var confirm = new Button { Content = action };
            confirm.Click += (_, _) => dialog.Close(true);
            buttons.Children.Add(confirm);
        }
        dialog.Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(20), Spacing = 14,
            Children = { new ScrollViewer { MaxHeight = 520, Content = new TextBlock
                { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap } }, buttons }
        };
        return await dialog.ShowDialog<bool>(this);
    }

    protected override async void OnKeyDown(KeyEventArgs args)
    {
        base.OnKeyDown(args);
        if (args.Handled)
            return;

        if (args.Key == Key.F1) ShowHelp(this, args);
        else if (args.Key == Key.Escape && operation is not null) operation.Cancel();
        else if (operation is not null) return;
        else if (args.Key == Key.Delete && IsEditorFocused()) RemoveClip(this, args);
        else if (args.Key == Key.Space && IsEditorFocused()) TogglePlay(this, args);
        else if (args.Key is Key.Left or Key.Right && IsEditorFocused() && !playing)
            StepFrame(args.Key == Key.Left ? -1 : 1);
        else if ((args.KeyModifiers & KeyModifiers.Control) == 0) return;
        else
        {
            switch (args.Key)
            {
                case Key.Z: Undo(this, args); break;
                case Key.N: NewProject(this, args); break;
                case Key.O: OpenProject(this, args); break;
                case Key.I: AddFiles(this, args); break;
                case Key.S: await Save(args.KeyModifiers.HasFlag(KeyModifiers.Shift)); break;
                case Key.Enter when SyncButton.IsEnabled: Synchronize(this, args); break;
                default: return;
            }
        }
        args.Handled = true;
    }

    private void Cancel(object? sender, RoutedEventArgs args) => operation?.Cancel();

    private async Task Run(Func<CancellationToken, Task> action)
    {
        if (!ready || operation is not null)
            return;

        PausePlayback();
        StopDecoders();
        using var source = new CancellationTokenSource();
        operation = source;
        Refresh();
        try { await action(source.Token); }
        catch (OperationCanceledException) { StatusText.Text = "Операция отменена. Готовые результаты сохранены в списке."; }
        catch (Exception error) when (IsFileError(error)) { StatusText.Text = error.Message; }
        finally
        {
            operation = null;
            Refresh();
            RestartPreview();
        }
    }

    private static bool IsFileError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException;

    private void Refresh()
    {
        foreach (var clip in clips)
            clip.UpdateResult(clip == reference);

        var selected = ClipList.SelectedItem as ClipRow;
        bool editable = ready && operation is null;
        AddButton.IsEnabled = OpenButton.IsEnabled = NewButton.IsEnabled = ModeBox.IsEnabled =
            RangeBox.IsEnabled = ClipList.IsEnabled = editable;
        SyncButton.IsEnabled = editable && reference is { HasAudio: true } && clips.Count(clip => clip.HasAudio) >= 2;
        WideSyncButton.IsEnabled = SyncButton.IsEnabled;
        RangeBox.IsVisible = AnalysisRange is null;
        RangeBox.IsEnabled = editable && AnalysisRange is null;
        SearchDistanceLabel.Text = AnalysisRange is null ? "Широкий поиск, ± сек." : "Общий фрагмент I/O";
        SyncButton.Content = AnalysisRange is not null ? "Синхр. диапазон" : "Синхронизировать";
        SaveButton.IsEnabled = editable && media.Count > 0;
        ExportButton.IsEnabled = editable && clips.Count > 0;
        RemoveButton.IsEnabled = editable && selected is not null;
        UndoButton.IsEnabled = editable && undo.Count > 0;
        CancelButton.IsEnabled = operation is not null;
        PlayButton.IsEnabled = editable && clips.Count > 0;
        UpdateEditor();
    }
}

public sealed class ClipRow(string path) : INotifyPropertyChanged
{
    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(Path);
    public string Details { get; set; } = "";
    public string Status { get; set; } = "";
    public string Result { get; private set; } = "";
    public bool HasAudio { get; set; }
    public double? AutoOffset { get; set; }
    public double Adjustment { get; set; }
    public double? Correlation { get; set; }
    public double? Confidence { get; set; }
    public Waveform Wave { get; set; } = new(0, []);
    public MediaInfo? Info { get; set; }
    public Avalonia.Media.Imaging.WriteableBitmap? Poster { get; set; }
    public double Position => (AutoOffset ?? 0) + Adjustment;
    public double SourceDuration => Math.Max(Math.Max(0.01, SourceOut ?? SourceIn + 0.000001),
        Info?.Duration?.TotalSeconds ?? StoredSourceDuration ?? Wave.Seconds);
    public double? StoredSourceDuration { get; set; }
    public double SourceIn { get; set; }
    public double? SourceOut { get; set; }
    public bool ManuallyPositioned { get; set; }
    public ClipTiming Timing => new(Position, SourceIn, SourceOut ?? SourceDuration);
    public double VisibleStart => Timing.Visible.Start;
    public double VisibleEnd => Timing.Visible.End;
    public double Duration => Timing.Visible.Length;

    public event PropertyChangedEventHandler? PropertyChanged;

    public SavedClip Snapshot() => new(Path, AutoOffset, Adjustment, Correlation, Status.Length > 0
        ? Status : Adjustment != 0 ? "Ручная поправка" : HasAudio ? "Ожидает синхронизации" : Details, SourceIn, SourceOut, ManuallyPositioned, SourceDuration, Confidence);

    public void UpdateResult(bool isReference)
    {
        var snapshot = Snapshot();
        string result = isReference ? "Эталон · 0 с" : snapshot.Offset is double offset
            ? $"Начало {offset + SourceIn:+0.000;-0.000;0.000} с"
                + (Adjustment != 0 ? $" · поправка {Adjustment:+0.000;-0.000} с" : "")
                + (Confidence is double score ? $" · оценка совпадения {score:F3}" : Correlation is double oldScore ? $" · корреляция {oldScore:F3}" : "")
            : Status;
        if (result == Result)
            return;
        Result = result;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Result)));
    }
}


