using SoundFingerprinting.Audio;
using SoundFingerprinting.Builder;
using SoundFingerprinting.Data;
using SoundFingerprinting.InMemory;
using SoundFingerprinting.Query;
using SoundFingerprinting.Strides;

namespace AudioSync.Core;

internal sealed record FingerprintHit(double Offset, double Confidence, double Score, double Coverage,
    double ReferenceMatchStart, double CandidateMatchStart);

internal static class FingerprintMatcher
{
    internal const int SampleRate = 5512;
    internal const double MinimumWindow = 1.5;

    internal static async Task<(FingerprintHit? Match, bool Ambiguous)> MatchAsync(AudioData reference, AudioData candidate,
        double minimumLag, double maximumLag, SyncMode mode, CancellationToken token, Action<string>? stage = null, Action<ResultEntry[]>? details = null)
    {
        token.ThrowIfCancellationRequested();
        if (reference.SampleRate != SampleRate || candidate.SampleRate != SampleRate)
            throw new ArgumentException("Для отпечатков нужен моно PCM на 5512 Гц.");
        int stride = mode == SyncMode.Precise ? 64 : 128;
        var index = new InMemoryModelService();
        stage?.Invoke("Построение отпечатков камеры…");
        var fingerprints = await FingerprintCommandBuilder.Instance.BuildFingerprintCommand()
            .From(new AudioSamples(candidate.Samples, "candidate", SampleRate))
            .WithFingerprintConfig(config =>
            {
                config.Audio.Stride = new IncrementalStaticStride(stride);
                return config;
            }).Hash().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        await index.InsertAsync(new TrackInfo("candidate", "candidate", ""), fingerprints, token).ConfigureAwait(false);
        stage?.Invoke("Поиск совпадающих отпечатков…");
        var result = await QueryCommandBuilder.Instance.BuildQueryCommand()
            .From(new AudioSamples(reference.Samples, "reference", SampleRate))
            .WithQueryConfig(config =>
            {
                config.Audio.Stride = new IncrementalStaticStride(stride);
                return config;
            })
            .UsingServices(index).Query(token).ConfigureAwait(false);
        var entries = result.Audio?.ResultEntries.ToArray() ?? [];
        details?.Invoke(entries);
        var hits = entries.Select(item => new FingerprintHit(FindOffset(item),
            item.Confidence, item.Score, item.TrackCoverageWithPermittedGapsLength, item.QueryMatchStartsAt,
            item.TrackMatchStartsAt));
        return Pick(hits, minimumLag, maximumLag, (double)stride / SampleRate);
    }

    internal static double FindOffset(ResultEntry match)
    {
        // Use the center of the fingerprint timestamp differences instead of the start of the detected span.
        var offsets = match.Coverage.BestPath.Where(hit => hit.Type == MatchedWithType.Fingerprint)
            .Select(hit => (double)hit.QueryMatchAt - hit.TrackMatchAt).Order().ToArray();
        return offsets.Length == 0 ? match.TrackStartsAt
            : (offsets[(offsets.Length - 1) / 2] + offsets[offsets.Length / 2]) / 2;
    }

    internal static (FingerprintHit? Match, bool Ambiguous) Pick(IEnumerable<FingerprintHit> hits,
        double minimumLag, double maximumLag, double grid)
    {
        var ranked = hits.Where(hit => double.IsFinite(hit.Offset) && hit.Offset >= minimumLag - grid &&
            hit.Offset <= maximumLag + grid && hit.Confidence >= 0.25 && hit.Coverage >= 1.5 && hit.Score >= 5)
            .OrderByDescending(hit => hit.Score).ThenByDescending(hit => hit.Confidence).ToArray();
        if (ranked.Length == 0) return (null, false);
        var best = ranked[0];
        if (ranked.Skip(1).Any(hit => Math.Abs(hit.Offset - best.Offset) > 0.12 &&
            hit.Score >= best.Score * 0.75 && hit.Coverage >= best.Coverage * 0.7))
            return (null, true);

        return (best with { Offset = Math.Clamp(best.Offset, minimumLag, maximumLag) }, false);
    }
}
