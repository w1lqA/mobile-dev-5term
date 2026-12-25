using AudioSync.Core;
using Xunit;

namespace AudioSync.Tests;

public sealed class SynchronizerTests
{
    [Theory]
    [InlineData(0.5)]
    [InlineData(-0.75)]
    public async Task FingerprintsRecoverSignedOffset(double expected)
    {
        const int rate = FingerprintMatcher.SampleRate;
        var random = new Random(734);
        var source = new float[rate * 9];
        float previous = 0;
        for (int i = 0; i < source.Length; i++)
        {
            previous = previous * 0.62f + (random.NextSingle() - 0.5f) * 0.3f;
            source[i] = previous * (float)(0.6 + 0.33 * Math.Sin(i * 0.001));
        }

        int start = 2 * rate;
        int offset = (int)Math.Round(expected * rate);
        var reference = new AudioData(source[start..(start + 5 * rate)], rate);
        var candidate = new AudioData(source[(start + offset)..(start + offset + 5 * rate)], rate);
        var result = await FingerprintMatcher.MatchAsync(reference, candidate, -2, 2, SyncMode.Fast,
            TestContext.Current.CancellationToken);
        Assert.NotNull(result.Match);
        Assert.False(result.Ambiguous);
        Assert.InRange(result.Match.Offset, expected - 0.04, expected + 0.04);
    }

    [Fact]
    public void SeparateStrongMatchesLeavePositionAmbiguous()
    {
        var result = FingerprintMatcher.Pick([
            new FingerprintHit(2, 0.93, 120, 6, 2, 0),
            new FingerprintHit(13, 0.92, 113, 6, 13, 0)
        ], -20, 20, 0.025);
        Assert.Null(result.Match);
        Assert.True(result.Ambiguous);
    }

    [Fact]
    public void AStrongerMatchOutsideTheLocalWindowCannotOverrideManualPosition()
    {
        var result = FingerprintMatcher.Pick([
            new FingerprintHit(0, 0.99, 300, 6, 0, 0),
            new FingerprintHit(5.2, 0.90, 100, 4, 5.2, 0)
        ], 4, 6, 0.025);
        Assert.NotNull(result.Match);
        Assert.Equal(5.2, result.Match.Offset);
    }

    [Fact]
    public async Task SilenceDoesNotMatch()
    {
        var silence = new AudioData(new float[FingerprintMatcher.SampleRate * 4], FingerprintMatcher.SampleRate);
        var result = await FingerprintMatcher.MatchAsync(silence, silence, -3, 3, SyncMode.Fast,
            TestContext.Current.CancellationToken);
        Assert.Null(result.Match);
    }
}
