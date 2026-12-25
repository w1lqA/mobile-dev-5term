using System.Text.Json;
using AudioSync.Core;
using Xunit;

namespace AudioSync.Tests;

public sealed class ProjectTests
{
    [Fact]
    public void WaveformRetainsNegativeAndPositivePeaks()
    {
        var wave = Waveform.Create(new AudioData([-0.5f, 0.3f, -0.1f, 0.9f], 4), 2,
            TestContext.Current.CancellationToken);
        Assert.Equal(1, wave.Seconds);
        Assert.Equal(new[] { new WavePeak(-0.5f, 0.3f), new WavePeak(-0.1f, 0.9f) }, wave.Peaks);
    }

    [Fact]
    public async Task PersistsManualOffsetsAndExportsBothFormats()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "scene.audiosync.json");
        var clip = new SavedClip(Path.Combine(root, "камера, 2.mp4"), -1.5, 0.25, 0.91, "Готово", Confidence: 0.88);
        var project = new SyncProject(4, "Scene", null, new AnalysisOptions(SyncMode.Precise, 40), [clip]);
        try
        {
            await ProjectFiles.SaveAsync(path, project);
            var loaded = await ProjectFiles.LoadAsync(path);
            Assert.Equal(project.Analysis, loaded.Analysis);
            Assert.Equal(clip, Assert.Single(loaded.Clips));
            Assert.Equal(-1.25, loaded.Clips[0].Offset);
            var settingsPath = Path.Combine(root, "settings.json");
            var settings = new UserSettings(true, project.Analysis);
            await ProjectFiles.SaveAsync(settingsPath, settings);
            Assert.Equal(settings, await ProjectFiles.ReadAsync<UserSettings>(settingsPath));

            var csv = Path.Combine(root, "result.csv");
            var json = Path.Combine(root, "result.json");
            await ProjectFiles.ExportAsync(csv, loaded.Clips);
            await ProjectFiles.ExportAsync(json, loaded.Clips);
            var token = TestContext.Current.CancellationToken;
            Assert.Contains("\"камера, 2.mp4\"", await File.ReadAllTextAsync(csv, token));
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(json, token));
            Assert.Equal(-1250, document.RootElement[0].GetProperty("offsetMilliseconds").GetDouble());
            Assert.Equal(0.88, document.RootElement[0].GetProperty("confidence").GetDouble());

            await ProjectFiles.SaveAsync(path, project with { Version = 99 });
            await Assert.ThrowsAsync<InvalidDataException>(() => ProjectFiles.LoadAsync(path));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
