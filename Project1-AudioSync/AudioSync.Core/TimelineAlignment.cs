namespace AudioSync.Core;

public readonly record struct TimeRange(double Start, double End)
{
    public double Length => End - Start;
    public TimeRange Shift(double seconds) => new(Start + seconds, End + seconds);
    public TimeRange Intersect(TimeRange other) => new(Math.Max(Start, other.Start), Math.Min(End, other.End));
    public TimeRange Expand(double seconds) => new(Start - seconds, End + seconds);
}

public readonly record struct ClipTiming(double SourceZero, double SourceIn, double SourceOut)
{
    public TimeRange Visible => new(SourceZero + SourceIn, SourceZero + SourceOut);

    public ClipTiming Trim(bool left, double timelineTime, double sourceDuration, double minimumDuration)
    {
        double sourceTime = timelineTime - SourceZero;
        return left
            ? this with { SourceIn = Math.Clamp(sourceTime, 0, Math.Max(0, SourceOut - minimumDuration)) }
            : this with { SourceOut = Math.Clamp(sourceTime, Math.Min(sourceDuration, SourceIn + minimumDuration), sourceDuration) };
    }
}

public readonly record struct AlignmentRequest(TimeRange ReferenceSource, TimeRange CandidateSource,
    double ReferenceWindowStart, double MinimumLag, double MaximumLag)
{
    public static AlignmentRequest? Create(ClipTiming reference, ClipTiming candidate, TimeRange? selection,
        double expectedSourceZero, double radius, bool searchWholeClip = false)
    {
        var anchor = selection is TimeRange range ? reference.Visible.Intersect(range) : reference.Visible;
        if (searchWholeClip && selection is not null)
        {
            var source = new TimeRange(candidate.SourceIn, candidate.SourceOut);
            if (anchor.Length < 1 || source.Length < 1) return null;
            return new AlignmentRequest(anchor.Shift(-reference.SourceZero), source, anchor.Start,
                1 - source.Length, anchor.Length - 1);
        }

        var expected = candidate with { SourceZero = expectedSourceZero };
        var referenceWindow = anchor.Intersect(expected.Visible.Expand(radius));
        var candidateWindow = expected.Visible.Intersect(anchor.Expand(radius));
        if (referenceWindow.Length < 1 || candidateWindow.Length < 1)
            return null;

        var referenceSource = referenceWindow.Shift(-reference.SourceZero);
        var candidateSource = candidateWindow.Shift(-expectedSourceZero);
        double expectedLag = candidateWindow.Start - referenceWindow.Start;
        return new AlignmentRequest(referenceSource, candidateSource, referenceWindow.Start,
            expectedLag - radius, expectedLag + radius);
    }

    public double SourceZeroFromLag(double seconds) => ReferenceWindowStart + seconds - CandidateSource.Start;
}

public enum AlignmentStatus { Matched, NoOverlap, NoMatch, Ambiguous }
public sealed record TimelineMatch(AlignmentStatus Status, double? SourceZero = null, double? Confidence = null, double? ReferenceMatchStart = null, double? CandidateMatchStart = null, double? MatchLength = null);

public sealed class TimelineAlignment
{
    private readonly FfmpegAudioExtractor extractor = new();

    public async Task<TimelineMatch> MatchAsync(string referencePath, ClipTiming reference, string candidatePath,
        ClipTiming candidate, TimeRange? range, double center, double radius, AnalysisOptions options,
        CancellationToken cancellationToken, bool searchWholeClip = false, IProgress<AnalysisProgress>? progress = null)
    {
        options.Validate();
        if (AlignmentRequest.Create(reference, candidate, range, center, radius, searchWholeClip) is not { } request)
            return new(AlignmentStatus.NoOverlap);

        if (Math.Min(request.ReferenceSource.Length, request.CandidateSource.Length) < FingerprintMatcher.MinimumWindow)
            return new(AlignmentStatus.NoOverlap);
        const int rate = FingerprintMatcher.SampleRate;
        if (request.ReferenceSource.Length + request.CandidateSource.Length > 3600)
            throw new InvalidDataException("Слишком длинный диапазон анализа. Отметьте более короткий участок клавишами I и O.");

        progress?.Report(new("FFmpeg · эталон → моно PCM, 5 512 Гц"));
        var first = await Read(referencePath, request.ReferenceSource, rate, cancellationToken).ConfigureAwait(false);
        if (progress is not null)
            progress.Report(new("Спектрограмма эталона готова · подготовка камеры", Reference: await Task.Run(() => Spectrogram.Create(first, request.ReferenceSource.Start, cancellationToken), cancellationToken)));
        var second = await Read(candidatePath, request.CandidateSource, rate, cancellationToken).ConfigureAwait(false);
        if (progress is not null)
            progress.Report(new("Спектрограмма камеры готова", Candidate: await Task.Run(() => Spectrogram.Create(second, request.CandidateSource.Start, cancellationToken), cancellationToken)));
        var result = await Task.Run(() => FingerprintMatcher.MatchAsync(first, second, request.MinimumLag,
            request.MaximumLag, options.Mode, cancellationToken,
            progress is null ? null : stage => progress.Report(new(stage)),
            progress is null ? null : entries => progress.Report(new("Получены точки совпадений", Matches: entries.Select(entry =>
                new AnalysisCandidate(request.SourceZeroFromLag(FingerprintMatcher.FindOffset(entry)), entry.Confidence,
                    entry.Coverage.BestPath.Where(hit => hit.Type == SoundFingerprinting.Query.MatchedWithType.Fingerprint)
                        .Select(hit => new AnalysisPoint(request.ReferenceSource.Start + hit.QueryMatchAt,
                            request.CandidateSource.Start + hit.TrackMatchAt)).ToArray())).ToArray()))), cancellationToken).ConfigureAwait(false);
        if (result.Match is not { } match)
            return new(result.Ambiguous ? AlignmentStatus.Ambiguous : AlignmentStatus.NoMatch);

        return new(AlignmentStatus.Matched, request.SourceZeroFromLag(match.Offset), match.Confidence,
            request.ReferenceWindowStart + match.ReferenceMatchStart,
            request.CandidateSource.Start + match.CandidateMatchStart, match.Coverage);
    }

    private Task<AudioData> Read(string path, TimeRange range, int rate, CancellationToken token) =>
        extractor.ExtractAsync(path, rate, token, Math.Max(0, range.Start), range.Length);
}
