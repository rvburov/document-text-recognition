using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocumentTextRecognition.Core.Imaging;
using DocumentTextRecognition.Core.Matching;
using DocumentTextRecognition.Core.Ocr;
using DocumentTextRecognition.Core.Pdf;
using DocumentTextRecognition.Core.Recognition;
using DocumentTextRecognition.Core.Rename;
using DocumentTextRecognition.Core.Templates;

namespace DocumentTextRecognition.Quality;

internal sealed record FileNameVerificationCrop(string Role, int Page, NormRect Bounds, QualityCrop Crop,
    bool CanTeach, string? Problem = null);

/// <summary>Materializes one document's production field images on demand, without OCR or renaming.</summary>
internal static class FileNameVerificationCrops
{
    internal static Task<IReadOnlyList<FileNameVerificationCrop>> LoadAsync(string reportFolder,
        QualityAuditRow audit, CancellationToken ct = default) => Task.Run(() => Load(reportFolder, audit, ct), ct);

    internal static void ValidateTrainingFields(string reportFolder, QualityAuditRow audit,
        IReadOnlyList<FileNameTrainingField> fields, CancellationToken ct = default)
    {
        if (fields.Count == 0) return;
        if (fields.Count > 3 || fields.Select(f => f.Role).Distinct(StringComparer.Ordinal).Count() != fields.Count)
            throw new InvalidDataException("Выберите не больше одного изображения для каждой отдельной графы.");
        var folder = Path.GetFullPath(reportFolder);
        EnsurePlainPath(folder);
        var signature = AuditSignature(folder, audit);
        var cachePath = CachePath(folder, CacheKey(audit));
        var cache = File.Exists(cachePath) ? ReadJson<Cache>(cachePath)
            : throw new InvalidDataException("Сначала откройте вырезки и сверьте их с документом.");
        if (cache.AuditSignature != signature)
            throw new InvalidDataException("Изображения относятся к другой проверке или другому PDF.");
        foreach (var field in fields)
        {
            if (!IsIndividualRole(field.Role) || string.IsNullOrWhiteSpace(field.Truth) || field.Truth.Length > 4096 ||
                field.Truth.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
                throw new InvalidDataException("Для обучения нужен вручную проверенный текст одной строки отдельной графы.");
            var evidence = cache.Crops.FirstOrDefault(c => c.CanTeach && c.Role == field.Role && c.Crop == field.Crop)
                ?? throw new InvalidDataException("Изображение не соответствует проверенной графе этого документа.");
            if (!audit.Diagnostics.Any(d => d.Page == evidence.Page && d.Role == evidence.Role && d.Bounds == evidence.Bounds))
                throw new InvalidDataException("У изображения нет исходной привязки к графе документа.");
            ValidateCrop(folder, evidence.Crop, ct);
        }
    }

    internal static void ValidateLiveTrainingFields(string reportFolder, QualityAuditRow audit,
        IReadOnlyList<FileNameTrainingField> fields, CancellationToken ct = default)
    {
        if (fields.Count == 0) return;
        var context = ReadContext(reportFolder, audit, ct);
        var cache = ReadCache(context) ?? throw new InvalidDataException("Изображения ещё не получены.");
        if (cache.Signature != context.Signature)
            throw new InvalidDataException("Источник или шаблоны изменились после получения вырезок.");
        using var guard = OpenGuard(context.SourceFile);
        AssertSource(context, ct);
        ValidateTrainingFields(reportFolder, audit, fields, ct);
        AssertSource(context, ct);
    }

    private static IReadOnlyList<FileNameVerificationCrop> Load(string reportFolder, QualityAuditRow audit, CancellationToken ct)
    {
        var context = ReadContext(reportFolder, audit, ct);
        using var guard = OpenGuard(context.SourceFile);
        AssertSource(context, ct);
        if (ReadCache(context) is { } existing && existing.Signature == context.Signature)
        {
            foreach (var item in existing.Crops) ValidateCrop(context.Folder, item.Crop, ct);
            AssertSource(context, ct);
            return existing.Crops;
        }

        var originalMatches = MatchingTemplates(audit.Diagnostics);
        if (originalMatches.Count == 0) return [];
        var loaded = TemplateLibrary.LoadFolder(context.Options.TemplatesFolder, ct);
        var crops = new List<FileNameVerificationCrop>();
        try
        {
            var templates = loaded.Where(t => t.Template is not null).Select(t => t.Template!).ToArray();
            if (templates.Length == 0) throw new InvalidDataException("Исходные шаблоны не загружаются.");
            OcrComponents.ConfigureRuntime();
            using var pdf = PdfDocument.Open(context.SourceFile);
            foreach (var (page, templateName) in originalMatches.OrderBy(p => p.Key))
            {
                ct.ThrowIfCancellationRequested();
                var index = page - 1;
                if (index < 0 || index >= pdf.PageCount) throw new InvalidDataException("В отчёте указана отсутствующая страница.");
                var size = pdf.GetPageSize(index);
                using var render = pdf.RenderPage(index, PageFeatures.LongSide);
                using var features = PageFeatures.Build(PageImage.ToGray(render), render.Width / size.Width);
                var matched = TemplateMatcher.Match(features, size, templates);
                if (matched.Ambiguous || matched.Match is not { } match || match.Template.Name != templateName)
                    throw new InvalidDataException($"Совмещение страницы {page} изменилось. Выполните проверку PDF заново.");

                var frames = match.Template.Frames;
                var clipped = frames.Select(f => FieldCrop.ClippedText(pdf, index, size, features, match, f.Inner,
                    frames.Where(other => !ReferenceEquals(other, f)).Select(other => other.Inner))).FirstOrDefault(p => p is not null);
                foreach (var frame in frames)
                {
                    ct.ThrowIfCancellationRequested();
                    var role = frame.Role.ToString();
                    var original = audit.Diagnostics.Where(d => d.Page == page && d.Role == role && d.Bounds == frame.Inner).ToArray();
                    using var prepared = FieldCrop.Extract(pdf, index, size, features, match, frame.Inner);
                    var png = prepared.ToBytes(".png");
                    var sha = Convert.ToHexString(SHA256.HashData(png));
                    foreach (var recorded in original.Where(d => d.Crop is not null))
                    {
                        ValidateCrop(context.Folder, recorded.Crop!, ct);
                        if (!sha.Equals(recorded.Crop!.Sha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Новая вырезка отличается от сохранённого изображения. Выполните проверку заново.");
                    }
                    var image = SaveCrop(context, page, role, sha, png);
                    var canTeach = IsIndividualRole(role) && original.Length > 0 && clipped is null;
                    var problem = role == "Combined" ? "Общая область показана целиком. Для обучения нужны отдельные однострочные графы."
                        : clipped is not null ? "Область могла обрезать текст; используйте её только для просмотра и проверьте шаблон."
                        : original.Length == 0 ? "В первоначальной проверке эта графа не дошла до OCR; образец для обучения не подтверждён." : null;
                    crops.Add(new(role, page, frame.Inner, image, canTeach, problem));
                }
            }
            AssertSource(context, ct);
            var fresh = ReadContext(reportFolder, audit, ct);
            if (fresh.Signature != context.Signature) throw new InvalidDataException("Шаблоны изменились при получении вырезок.");
            ct.ThrowIfCancellationRequested();
            WriteCache(context, new(context.Signature, context.AuditSignature, crops));
            return crops;
        }
        finally { foreach (var item in loaded) item.Template?.Dispose(); }
    }

    private static Context ReadContext(string reportFolder, QualityAuditRow audit, CancellationToken ct)
    {
        var folder = Path.GetFullPath(reportFolder);
        EnsurePlainPath(folder);
        var auditSignature = AuditSignature(folder, audit);
        var sha = audit.Sha256!;
        var options = ReadJson<QualityAuditOptions>(Path.Combine(folder, "options.json"));
        var sourceRoot = Path.GetFullPath(options.SourceFolder);
        var templateRoot = Path.GetFullPath(options.TemplatesFolder);
        EnsurePlainPath(sourceRoot);
        EnsurePlainPath(templateRoot);
        if (Inside(sourceRoot, folder) || Inside(templateRoot, folder))
            throw new InvalidDataException("Вырезки нельзя сохранять внутри папки исходных PDF или шаблонов.");
        if (Path.IsPathRooted(audit.RelativePath)) throw new InvalidDataException("В отчёте указан абсолютный путь документа.");
        var sourceFile = Path.GetFullPath(Path.Combine(sourceRoot, audit.RelativePath));
        if (!Inside(sourceRoot, sourceFile)) throw new InvalidDataException("Путь документа выходит за исходную папку.");
        EnsurePlainPath(sourceFile);
        if (!HashFile(sourceFile, ct).Equals(sha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("PDF изменился после проверки. Старые вырезки нельзя использовать для новых подписей.");

        var snapshots = ReadJson<Snapshot[]>(Path.Combine(folder, "templates.json"));
        var current = TemplateLibrary.ListFiles(templateRoot).Select(Path.GetFullPath).Order(StringComparer.Ordinal).ToArray();
        var recorded = snapshots.Select(s => Path.GetFullPath(s.File)).Order(StringComparer.Ordinal).ToArray();
        if (!current.SequenceEqual(recorded, PathComparer))
            throw new InvalidDataException("Состав папки шаблонов изменился после проверки.");
        foreach (var item in snapshots)
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(item.File);
            if (item.Unchanged != true || !string.Equals(Path.GetDirectoryName(path), Path.TrimEndingDirectorySeparator(templateRoot), FileNames.PathComparison) ||
                !string.Equals(Path.GetFullPath(item.Sidecar), TemplateMarkupStore.PathFor(path), FileNames.PathComparison))
                throw new InvalidDataException("В отчёте нет подтверждённого исходного шаблона.");
            EnsurePlainPath(path);
            if (!HashFile(path, ct).Equals(item.PdfSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("PDF шаблона изменился после проверки.");
            string? sidecar = null;
            if (File.Exists(item.Sidecar)) { EnsurePlainPath(item.Sidecar); sidecar = HashFile(item.Sidecar, ct); }
            if (!string.Equals(sidecar, item.SidecarSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Разметка шаблона изменилась после проверки.");
        }
        var signature = Digest(JsonSerializer.Serialize(new
        {
            Audit = auditSignature, Templates = snapshots,
            Core = HashFile(typeof(DocumentReader).Assembly.Location, ct),
        }, QualityFiles.Json));
        return new(folder, sourceFile, sha, options, signature, auditSignature, CacheKey(audit));
    }

    private static Dictionary<int, string> MatchingTemplates(IEnumerable<QualityAuditEvent> diagnostics)
    {
        var result = new Dictionary<int, string>();
        const string prefix = "Шаблон «";
        const string suffix = "»: совпадение формы ";
        foreach (var item in diagnostics.Where(d => d.Stage == "Совмещение" && d.Page > 0 && d.Message.StartsWith(prefix, StringComparison.Ordinal)))
        {
            var end = item.Message.LastIndexOf(suffix, StringComparison.Ordinal);
            if (end > prefix.Length) result[item.Page] = item.Message[prefix.Length..end];
        }
        return result;
    }

    private static QualityCrop SaveCrop(Context context, int page, string role, string sha, byte[] bytes)
    {
        var relative = $"crops/verify-{context.Key}/p{page}-{role}-{sha}.png";
        var path = Path.Combine(context.Folder, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        EnsurePlainPath(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            EnsurePlainPath(path);
            if (HashFile(path, CancellationToken.None) != sha) throw new InvalidDataException("Файл вырезки был изменён.");
        }
        else
        {
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            output.Write(bytes);
        }
        return new(relative, sha);
    }

    private static Cache? ReadCache(Context context)
    {
        var path = CachePath(context);
        return File.Exists(path) ? ReadJson<Cache>(path) : null;
    }

    private static void WriteCache(Context context, Cache cache)
    {
        var path = CachePath(context);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        EnsurePlainPath(Path.GetDirectoryName(path)!);
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, ".preview-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, cache, QualityFiles.Json);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static string AuditSignature(string folder, QualityAuditRow audit)
    {
        if (audit.Sha256 is not { } sha || !IsSha(sha) || !sha.Equals(audit.Sha256After, StringComparison.OrdinalIgnoreCase) || audit.Status == "changed")
            throw new InvalidDataException("Неизменность исходного PDF не подтверждена; выполните проверку заново.");
        var run = ReadJson<QualityAuditManifest>(Path.Combine(folder, QualityFiles.Run));
        if (run.SchemaVersion != QualityFiles.SchemaVersion || string.IsNullOrWhiteSpace(run.RunId))
            throw new InvalidDataException("Неподдерживаемый отчёт проверки.");
        return Digest(JsonSerializer.Serialize(new
        {
            run.RunId, audit.Id, audit.RelativePath, SourceSha256 = sha.ToUpperInvariant(),
            Fields = audit.Diagnostics.Where(d => d.Role is not null).Select(d => new { d.Page, d.Role, d.Bounds }),
            Matches = MatchingTemplates(audit.Diagnostics),
        }, QualityFiles.Json));
    }
    private static string CacheKey(QualityAuditRow audit) => Digest(audit.Id + "\n" + audit.RelativePath)[..24];
    private static string CachePath(Context context) => CachePath(context.Folder, context.Key);
    private static string CachePath(string folder, string key) => Path.Combine(folder, "evidence", key + ".json");
    private static void ValidateCrop(string folder, QualityCrop crop, CancellationToken ct)
    {
        var path = QualityFeedbackExport.ResolveCrop(folder, crop);
        if (!HashFile(path, ct).Equals(crop.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Содержимое вырезки изменилось после проверки.");
    }
    private static T ReadJson<T>(string path)
    {
        EnsurePlainPath(path);
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path), QualityFiles.Json)
            ?? throw new InvalidDataException("Пустой файл отчёта: " + Path.GetFileName(path));
    }
    private static FileStream OpenGuard(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    private static void AssertSource(Context context, CancellationToken ct)
    {
        EnsurePlainPath(context.SourceFile);
        if (!HashFile(context.SourceFile, ct).Equals(context.SourceSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Исходный PDF изменился во время проверки вырезок.");
    }
    private static string HashFile(string path, CancellationToken ct)
    {
        using var input = File.OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) > 0) { ct.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, count); }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool IsSha(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
    private static bool IsIndividualRole(string role) => role is "Designation" or "Name" or "Type";
    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static bool Inside(string root, string path) => string.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(path), FileNames.PathComparison) ||
        path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, FileNames.PathComparison);
    private static void EnsurePlainPath(string path)
    {
        for (string? current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Файл или папка отчёта находятся по ссылке: " + current);
    }

    private sealed record Context(string Folder, string SourceFile, string SourceSha256, QualityAuditOptions Options,
        string Signature, string AuditSignature, string Key);
    private sealed record Cache(string Signature, string AuditSignature, IReadOnlyList<FileNameVerificationCrop> Crops);
    private sealed record Snapshot(string File, string PdfSha256, string Sidecar, string? SidecarSha256,
        string? PdfSha256After = null, string? SidecarSha256After = null, bool? Unchanged = null, string? Problem = null);
}
