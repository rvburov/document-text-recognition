using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocumentTextRecognition.Common;

namespace DocumentTextRecognition.Quality;

internal sealed class FileNameVerificationSession(QualityAuditOptions options, QualityAuditManifest? previous = null)
{
    internal string Folder => options.OutputFolder;
    internal QualityAuditManifest? Previous => previous;

    internal static FileNameVerificationSession Create(string source, string templates, bool recursive, int workers)
    {
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        templates = Path.TrimEndingDirectorySeparator(Path.GetFullPath(templates));
        var key = $"{source}\0{templates}\0{recursive}";
        if (OperatingSystem.IsWindows()) key = key.ToUpperInvariant();
        var parent = Path.Combine(AppInfo.DataDir, "name-verification",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        var folder = Path.Combine(parent, $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}");
        return new(new(source, templates, folder, recursive, null, Math.Clamp(workers, 0, 8), false));
    }

    internal FileNameVerificationSession? FindPrevious()
    {
        var parent = Path.GetDirectoryName(Folder)!;
        if (!Directory.Exists(parent)) return null;
        foreach (var path in Directory.EnumerateDirectories(parent).OrderDescending(StringComparer.Ordinal))
        {
            var manifestPath = Path.Combine(path, QualityFiles.Run);
            if (!File.Exists(manifestPath) || !File.Exists(Path.Combine(path, QualityFiles.Rows))) continue;
            try
            {
                var saved = JsonSerializer.Deserialize<QualityAuditManifest>(File.ReadAllText(manifestPath), QualityFiles.Json);
                if (saved is { SchemaVersion: QualityFiles.SchemaVersion, Processed: > 0, State: "completed" or "stopped" or "failed" })
                    return new(options with { OutputFolder = path }, saved);
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                AppLog.Error("Не удалось открыть предыдущую проверку имён", ex);
            }
        }
        return null;
    }

    internal IReadOnlyList<FileNameVerificationRow> Run(IProgress<FileNameVerificationProgress> progress, CancellationToken ct)
    {
        var update = Stopwatch.StartNew();
        progress.Report(new(0, null, previous is null ? "Поиск PDF и загрузка шаблонов…" : "Открытие сохранённой проверки…"));
        var manifest = previous ?? QualityAuditRunner.Run(options, ct, counts: (done, total) =>
        {
            if (done != 0 && done != total && update.ElapsedMilliseconds < 100) return;
            update.Restart();
            var message = done == 0 ? "Загрузка шаблонов и компонентов OCR…" : $"Проверено {done} из {total} PDF…";
            progress.Report(new(done, total, message));
        });

        // Even after cancellation, return the completed rows and make them reviewable.
        var rows = QualityFiles.ReadRows(Folder)
            .Select(row => new FileNameVerificationRow(row, ReadReview(row.Id)))
            .OrderBy(row => row.Audit.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Audit.RelativePath, StringComparer.Ordinal)
            .ToArray();
        if (rows.Length != manifest.Processed)
            throw new InvalidDataException("Число строк в журнале проверки не совпадает с итогом запуска.");

        var message = manifest.State switch
        {
            "stopped" => $"Проверка остановлена. Обработано {manifest.Processed} из {manifest.Selected}.",
            "failed" => $"Проверка завершилась с ошибкой. {manifest.Problem}",
            _ when manifest.Found == 0 => "В папке нет PDF для проверки.",
            _ => $"Проверено {manifest.Processed} из {manifest.Found} PDF. {manifest.Problem}".TrimEnd(),
        };
        if (previous is not null) message = $"Проверка от {manifest.StartedUtc.ToLocalTime():dd.MM.yyyy HH:mm}. {message}";
        progress.Report(new(manifest.Processed, manifest.Selected, message));
        return rows;
    }

    internal string PdfPath(FileNameVerificationRow row)
    {
        var candidate = Path.GetFullPath(Path.Combine(options.SourceFolder, row.Audit.RelativePath));
        var relative = Path.GetRelativePath(options.SourceFolder, candidate);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || !string.Equals(Path.GetExtension(candidate), ".pdf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Путь к PDF выходит за пределы исходной папки.");
        return candidate;
    }

    internal void SaveReview(FileNameVerificationRow row)
    {
        var path = ReviewPath(row.Audit.Id);
        if (row.Review is null)
        {
            File.Delete(path);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(row.Review, QualityFiles.Json));
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private FileNameReview? ReadReview(string id)
    {
        var path = ReviewPath(id);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<FileNameReview>(File.ReadAllText(path), QualityFiles.Json) : null;
    }

    private string ReviewPath(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Any(c => !char.IsAsciiDigit(c)))
            throw new InvalidDataException("Неизвестный номер файла в журнале проверки.");
        return Path.Combine(Folder, "review", id + ".json");
    }
}
