using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AudioSync.Core;

public enum SyncMode { Fast, Precise }

public sealed record AnalysisOptions(SyncMode Mode = SyncMode.Fast, int MaxOffsetSeconds = 60)
{
    public void Validate()
    {
        if (!Enum.IsDefined(Mode) || MaxOffsetSeconds is < 1 or > 600)
            throw new InvalidDataException("Выберите режим анализа и диапазон от 1 до 600 секунд.");
    }
}

public sealed record SavedClip(string Path, double? AutoOffset, double Adjustment, double? Correlation, string Status, double SourceIn = 0, double? SourceOut = null, bool ManuallyPositioned = false, double? SourceDuration = null, double? Confidence = null)
{
    public double? Offset => AutoOffset is double offset ? offset + Adjustment : Adjustment == 0 ? null : Adjustment;
}

public sealed record SyncProject(int Version, string Name, string? ReferencePath, AnalysisOptions Analysis, SavedClip[] Clips, string[]? MediaPool = null, double? RangeIn = null, double? RangeOut = null);
public sealed record UserSettings(bool Dark, AnalysisOptions Analysis);

public static class ProjectFiles
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static async Task<T> ReadAsync<T>(string path)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions)
            ?? throw new InvalidDataException("Файл не содержит данных.");
    }

    public static async Task<SyncProject> LoadAsync(string path)
    {
        var project = await ReadAsync<SyncProject>(path);
        if (project.Version is not (1 or 2 or 3 or 4) || project.Analysis is null || project.Clips is null ||
            project.Clips.Any(clip => clip is null || string.IsNullOrWhiteSpace(clip.Path) ||
                !Path.IsPathFullyQualified(clip.Path) || !double.IsFinite(clip.Adjustment) ||
                Math.Abs(clip.Adjustment) > 86400 ||
                !double.IsFinite(clip.SourceIn) || clip.SourceIn < 0 ||
                (clip.SourceDuration is double duration && (!double.IsFinite(duration) || duration <= clip.SourceIn || clip.SourceOut > duration)) ||
                (clip.SourceOut is double trimEnd && (!double.IsFinite(trimEnd) || trimEnd <= clip.SourceIn)) ||
                (clip.AutoOffset is double offset && (!double.IsFinite(offset) || Math.Abs(offset) > 86400)) ||
                (clip.Correlation is double score && !(score is >= -1 and <= 1)) ||
                (clip.Confidence is double confidence && !(confidence is >= 0 and <= 1))))
            throw new InvalidDataException("Неверный формат или версия проекта.");
        if (project.MediaPool?.Any(path => string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) == true)
            throw new InvalidDataException("В медиапуле есть неверный путь.");
        if (project.RangeIn is double from && !double.IsFinite(from) || project.RangeOut is double to && !double.IsFinite(to) ||
            project.RangeIn is double start && project.RangeOut is double end && start >= end)
            throw new InvalidDataException("Неверные границы анализа.");
        project.Analysis.Validate();
        if (project.Clips.Select(clip => clip.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != project.Clips.Length ||
            (project.ReferencePath is not null && !project.Clips.Any(clip => clip.Path == project.ReferencePath)))
            throw new InvalidDataException("В проекте есть дубликаты или отсутствует эталон.");
        return project;
    }

    public static Task SaveAsync<T>(string path, T value) =>
        WriteAsync(path, JsonSerializer.Serialize(value, JsonOptions));

    public static Task ExportAsync(string path, IEnumerable<SavedClip> clips)
    {
        var rows = clips.Select(clip => new ResultRow(Path.GetFileName(clip.Path), clip.Path,
            clip.Offset + clip.SourceIn, (clip.Offset + clip.SourceIn) * 1000, clip.Correlation, clip.Status, clip.SourceIn, clip.SourceOut, clip.Confidence)).ToArray();
        if (!string.Equals(Path.GetExtension(path), ".csv", StringComparison.OrdinalIgnoreCase))
            return SaveAsync(path, rows);

        var text = new StringBuilder("file,path,offsetSeconds,offsetMilliseconds,correlation,status,sourceIn,sourceOut,confidence\r\n");
        foreach (var row in rows)
            text.AppendJoin(',', Csv(row.File), Csv(row.Path), Number(row.OffsetSeconds),
                Number(row.OffsetMilliseconds), Number(row.Correlation), Csv(row.Status ?? ""), Number(row.SourceIn), Number(row.SourceOut), Number(row.Confidence)).Append("\r\n");
        return WriteAsync(path, text.ToString(), new UTF8Encoding(true));
    }

    private static string Csv(string value) =>
        "\"" + (value.Length > 0 && "=+-@\t\r\n".Contains(value[0]) ? "'" : "") + value.Replace("\"", "\"\"") + "\"";

    private static string Number(double? value) => value?.ToString("G17", CultureInfo.InvariantCulture) ?? "";

    internal static async Task WriteAsync(string path, string content, Encoding? encoding = null)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, content, encoding ?? new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private sealed record ResultRow(string File, string Path, double? OffsetSeconds,
        double? OffsetMilliseconds, double? Correlation, string Status, double SourceIn, double? SourceOut, double? Confidence);
}
