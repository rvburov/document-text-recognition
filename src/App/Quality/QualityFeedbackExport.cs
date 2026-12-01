using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocumentTextRecognition.Core.Recognition;

namespace DocumentTextRecognition.Quality;

internal static class QualityFeedbackExport
{
    internal static int Write(string folder, IReadOnlyDictionary<string, QualityReviewDecision> decisions)
    {
        var temporary = Path.Combine(folder, $".feedback-{Guid.NewGuid():N}.tmp");
        try
        {
            int count;
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                count = WriteSamples(folder, decisions, writer);
            File.Move(temporary, Path.Combine(folder, QualityFiles.Feedback), overwrite: true);
            return count;
        }
        finally { File.Delete(temporary); }
    }

    private static int WriteSamples(string folder, IReadOnlyDictionary<string, QualityReviewDecision> decisions, TextWriter writer)
    {
        var count = 0;
        foreach (var row in QualityFiles.ReadRows(folder))
        {
            if (!decisions.TryGetValue(row.Id, out var decision) || !decision.VerifiedSingleLineCrops ||
                decision.ExpectedFields is not { } truth || row.Sha256 is not { } sourceHash ||
                !IsSha256(sourceHash) || sourceHash != row.Sha256After)
                continue;
            foreach (var (role, label) in Fields(truth))
            {
                if (string.IsNullOrWhiteSpace(label) || label.Any(char.IsControl)) continue;
                var crops = row.Diagnostics.Where(e => e.Role == role && e.Crop is not null).ToArray();
                if (crops.Length == 0 || crops.Select(e => e.Page).Distinct().Count() != 1 ||
                    crops.Select(e => e.Crop!.Sha256).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1)
                    continue;

                var crop = crops[0].Crop!;
                var file = ResolveCrop(folder, crop);
                using var input = File.OpenRead(file);
                if (!Convert.ToHexString(SHA256.HashData(input)).Equals(crop.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Вырезка «{crop.File}» изменилась после проверки.");
                var sample = new QualityFeedbackSample(QualityFiles.SchemaVersion, true, sourceHash, role, label, true, crop);
                writer.WriteLine(JsonSerializer.Serialize(sample, QualityFiles.Json));
                count++;
            }
        }
        return count;
    }

    internal static string ResolveCrop(string folder, QualityCrop crop)
    {
        // Report-relative paths must stay in the dedicated image folder, including after symlink resolution.
        var parts = crop.File.Split('/');
        if (parts.Length < 2 || parts[0] != "crops" || !IsSha256(crop.Sha256) ||
            parts.Skip(1).Any(p => string.IsNullOrEmpty(p) || p is "." or ".." ||
                p.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))) ||
            !parts[^1].EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("В журнале указан недопустимый путь к вырезке.");
        var path = Path.GetFullPath(folder);
        foreach (var part in parts)
        {
            path = Path.Combine(path, part);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Вырезка находится по ссылке. Нужен исходный файл отчёта.");
        }
        return path;
    }

    private static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    private static (string Role, string Text)[] Fields(FieldValues fields) =>
        [("Designation", fields.Designation), ("Name", fields.Name), ("Type", fields.Type)];
}
