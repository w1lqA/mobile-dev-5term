namespace AudioSync.Core;

public readonly record struct TimeRange(double Start, double End)
{
    public double Length => End - Start;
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

public enum AlignmentStatus { Matched, NoOverlap, NoMatch, Ambiguous }
public sealed record TimelineMatch(AlignmentStatus Status, double? SourceZero = null, double? Confidence = null, double? ReferenceMatchStart = null, double? CandidateMatchStart = null, double? MatchLength = null);

public sealed class TimelineAlignment
{
    private readonly FfmpegAudioExtractor extractor = new();

    public async Task<TimelineMatch> MatchAsync(string referencePath, double referenceDuration, string candidatePath,
        double candidateDuration, AnalysisOptions options, CancellationToken cancellationToken,
        double? maxOffset = null, IProgress<AnalysisProgress>? progress = null)
    {
        options.Validate();
        const double minimum = FingerprintMatcher.MinimumWindow;
        if (referenceDuration < minimum || candidateDuration < minimum)
            return new(AlignmentStatus.NoOverlap);
        double radius = maxOffset ?? double.PositiveInfinity;
        double lower = Math.Max(-radius, minimum - candidateDuration);
        double upper = Math.Min(radius, referenceDuration - minimum);
        const int rate = FingerprintMatcher.SampleRate;
        if (referenceDuration + candidateDuration > 3600)
            throw new InvalidDataException("Суммарная длительность пары превышает час.");

        progress?.Report(new("FFmpeg · эталон → моно PCM, 5 512 Гц"));
        var first = await extractor.ExtractAsync(referencePath, rate, cancellationToken).ConfigureAwait(false);
        if (progress is not null)
            progress.Report(new("Спектрограмма эталона готова · подготовка камеры", Reference: await Task.Run(() => Spectrogram.Create(first, 0, cancellationToken), cancellationToken)));
        var second = await extractor.ExtractAsync(candidatePath, rate, cancellationToken).ConfigureAwait(false);
        if (progress is not null)
            progress.Report(new("Спектрограмма камеры готова", Candidate: await Task.Run(() => Spectrogram.Create(second, 0, cancellationToken), cancellationToken)));
        var result = await Task.Run(() => FingerprintMatcher.MatchAsync(first, second, lower,
            upper, options.Mode, cancellationToken,
            progress is null ? null : stage => progress.Report(new(stage)),
            progress is null ? null : entries => progress.Report(new("Получены точки совпадений", Matches: entries.Select(entry =>
                new AnalysisCandidate(FingerprintMatcher.FindOffset(entry), entry.Confidence,
                    entry.Coverage.BestPath.Where(hit => hit.Type == SoundFingerprinting.Query.MatchedWithType.Fingerprint)
                        .Select(hit => new AnalysisPoint(hit.QueryMatchAt,
                            hit.TrackMatchAt)).ToArray())).ToArray()))), cancellationToken).ConfigureAwait(false);
        if (result.Match is not { } match)
            return new(result.Ambiguous ? AlignmentStatus.Ambiguous : AlignmentStatus.NoMatch);

        return new(AlignmentStatus.Matched, match.Offset, match.Confidence,
            match.ReferenceMatchStart,
            match.CandidateMatchStart, match.Coverage);
    }
}
