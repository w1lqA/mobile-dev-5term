using AudioSync.Core;

if (args.Length == 0 || args.Any(value => value is "-h" or "--help"))
{
    Console.WriteLine("""
        AudioSync
        info <file>   Метаданные медиафайла
        probe <file>  Параметры PCM
        sync [--mode fast|precise] [--max-offset N] [--output file.json|file.csv|file.fcpxml] <reference> <clip> [...]
        export <project.audiosync.json> <file.json|file.csv|file.fcpxml>
        """);
    return 0;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
try
{
    var token = cancellation.Token;
    switch (args)
    {
        case ["info", var infoPath]:
            var info = await new FfprobeMediaInfoProvider().ReadAsync(infoPath, token);
            Console.WriteLine($"{info.Duration} · {info.Width} × {info.Height} · звук: {(info.HasAudio ? "да" : "нет")}");
            return 0;
        case ["probe", var audioPath]:
            var audio = await new FfmpegAudioExtractor().ExtractAsync(audioPath, cancellationToken: token);
            Console.WriteLine(FormattableString.Invariant(
                $"{audio.SampleRate} Hz, {audio.Samples.Length} samples, {(double)audio.Samples.Length / audio.SampleRate:F3} s"));
            return 0;
        case ["sync", .. var parameters]:
            return await Sync(parameters, token);
        case ["export", var input, var output]:
            await WriteExport(output, (await ProjectFiles.LoadAsync(input)).Clips, token);
            return 0;
        default:
            throw new ArgumentException("Неизвестная команда. Используйте --help.");
    }
}
catch (OperationCanceledException) { return 130; }
catch (ArgumentException error) { Console.Error.WriteLine(error.Message); return 2; }
catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static async Task<int> Sync(string[] args, CancellationToken token)
{
    var paths = new List<string>();
    var options = new AnalysisOptions();
    string? output = null;
    bool optionsEnded = false;
    for (int i = 0; i < args.Length; i++)
    {
        string arg = args[i];
        if (!optionsEnded && arg == "--") { optionsEnded = true; continue; }
        if (optionsEnded || !arg.StartsWith("--", StringComparison.Ordinal))
        {
            paths.Add(Path.GetFullPath(arg));
            continue;
        }
        if (++i == args.Length)
            throw new ArgumentException($"Отсутствует значение параметра {arg}.");
        string value = args[i];
        switch (arg)
        {
            case "--mode" when value is "fast" or "precise":
                options = options with { Mode = value == "precise" ? SyncMode.Precise : SyncMode.Fast };
                break;
            case "--max-offset" when int.TryParse(value, out var seconds) && seconds is >= 1 and <= 600:
                options = options with { MaxOffsetSeconds = seconds };
                break;
            case "--output" when Path.GetExtension(value).ToLowerInvariant() is ".json" or ".csv" or ".fcpxml":
                output = value;
                break;
            default:
                throw new ArgumentException($"Неверный параметр или значение: {arg} {value}");
        }
    }

    if (paths.Count < 2)
        throw new ArgumentException("Укажите эталонный файл и хотя бы один клип.");

    var alignment = new TimelineAlignment();
    var probe = new FfprobeMediaInfoProvider();
    var reference = await ReadTiming(probe, paths[0], token);
    var results = new List<SavedClip> { new(paths[0], 0, 0, null, "Эталон") };
    foreach (string path in paths.Skip(1))
    {
        try
        {
            var clip = await ReadTiming(probe, path, token);
            var match = await alignment.MatchAsync(paths[0], reference, path, clip, null, 0,
                options.MaxOffsetSeconds, options, token);
            string status = match.Status switch
            {
                AlignmentStatus.Matched => "Синхронизирован",
                AlignmentStatus.Ambiguous => "Несколько сопоставимых совпадений",
                AlignmentStatus.NoOverlap => "Слишком короткий общий участок",
                _ => "Совпадение не найдено"
            };
            Console.WriteLine(match.SourceZero is double offset
                ? FormattableString.Invariant($"{Path.GetFileName(path)} · offset={offset:F4} s, confidence={match.Confidence:F3}, matched={match.MatchLength:F2} s")
                : $"{Path.GetFileName(path)} · {status}");
            results.Add(new SavedClip(path, match.SourceZero, 0, null, status, Confidence: match.Confidence));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException)
        {
            Console.Error.WriteLine($"{Path.GetFileName(path)} · {error.Message}");
            results.Add(new SavedClip(path, null, 0, null, error.Message));
        }
    }

    if (output is not null)
        await WriteExport(output, results, token);
    return results.Any(row => row.Offset is null) ? 3 : 0;
}

static async Task<ClipTiming> ReadTiming(FfprobeMediaInfoProvider probe, string path, CancellationToken token)
{
    var info = await probe.ReadAsync(path, token);
    if (!info.HasAudio || info.Duration is not TimeSpan duration || duration <= TimeSpan.Zero)
        throw new InvalidDataException("Для синхронизации нужен звуковой поток с известной длительностью.");
    return new ClipTiming(0, 0, duration.TotalSeconds);
}

static async Task WriteExport(string output, IReadOnlyList<SavedClip> rows, CancellationToken token)
{
    if (!Path.GetExtension(output).Equals(".fcpxml", StringComparison.OrdinalIgnoreCase))
    {
        await ProjectFiles.ExportAsync(output, rows);
        return;
    }

    var clips = new List<ResolveClip>();
    var probe = new FfprobeMediaInfoProvider();
    foreach (var row in rows.Where(row => row.Offset is not null))
        clips.Add(new ResolveClip(row.Path, row.Offset!.Value + row.SourceIn, await probe.ReadAsync(row.Path, token), row.SourceIn, row.SourceOut));
    await ResolveTimeline.ExportAsync(output, clips);
}