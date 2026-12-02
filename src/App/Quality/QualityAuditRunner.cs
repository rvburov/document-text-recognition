using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using DocumentTextRecognition.Common;
using DocumentTextRecognition.Core.Ocr;
using DocumentTextRecognition.Core.Recognition;
using DocumentTextRecognition.Core.Rename;
using DocumentTextRecognition.Core.Templates;

namespace DocumentTextRecognition.Quality;

/// <summary>
/// A read-only batch measurement. Only the dedicated report directory is written;
/// neither the rename runner nor the renamer is invoked. Paths are spooled to disk,
/// models are bounded by worker count, and diagnostic images live for one callback.
/// </summary>
internal static class QualityAuditRunner
{
    private const string InputList = "input-files.jsonl";
    private static readonly IComparer<string> FileOrder = Comparer<string>.Create((a, b) =>
    {
        var comparison = StringComparer.OrdinalIgnoreCase.Compare(a, b);
        return comparison != 0 ? comparison : StringComparer.Ordinal.Compare(a, b);
    });

    internal static QualityAuditManifest Run(QualityAuditOptions options, CancellationToken ct,
        Action<string>? progress = null, Action<int, int>? counts = null)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.SourceFolder));
        var templateFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.TemplatesFolder));
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.OutputFolder));
        ValidateFolders(source, templateFolder, folder);
        if (options.Limit is <= 0 || options.Workers is < 0 or > 8)
            throw new ArgumentException("Лимит должен быть положительным, число обработчиков — от 0 до 8.");
        Directory.CreateDirectory(folder);
        EnsureNoReparsePath(folder);
        if (Directory.EnumerateFileSystemEntries(folder).Any())
            throw new IOException("Для проверки нужна новая или пустая папка отчёта.");

        var started = DateTimeOffset.UtcNow;
        var elapsed = Stopwatch.StartNew();
        var runId = Guid.NewGuid().ToString("N");
        var manifestPath = Path.Combine(folder, QualityFiles.Run);
        // CreateNew is also the cross-process reservation: another audit cannot reuse this folder.
        using (new FileStream(manifestPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
        using var log = NewWriter(Path.Combine(folder, "audit.log"));
        using var rows = NewWriter(Path.Combine(folder, QualityFiles.Rows));
        var writeGate = new object();
        var found = 0;
        var selected = 0;
        var processed = 0;
        var workers = 0;
        var sourceChanges = 0;
        var fileErrors = 0;
        var discoveryErrors = 0;
        string? firstDiscoveryProblem = null;
        string? fatalProblem = null;
        string? tesseractVersion = null;
        string? modelTessdata = null;
        IReadOnlyDictionary<string, string>? modelHashes = null;
        var templateProblems = new List<string>();
        var templateSnapshots = new List<TemplateSnapshot>();
        var loaded = new List<TemplateLoad>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);

        void Notice(string message)
        {
            lock (writeGate)
            {
                log.WriteLine($"{DateTimeOffset.UtcNow:O} {message}");
                log.Flush();
                progress?.Invoke(message);
            }
        }

        QualityAuditManifest Manifest(string state, string? problem = null) => new(
            QualityFiles.SchemaVersion, runId, AppInfo.Version, started, state, found, selected,
            Volatile.Read(ref processed), workers, options.IncludeCrops, elapsed.Elapsed.TotalSeconds,
            problem, templateProblems.ToArray(), tesseractVersion, modelHashes);

        void WriteManifest(QualityAuditManifest manifest)
        {
            WriteTextAtomic(manifestPath, JsonSerializer.Serialize(manifest, QualityFiles.Json) + "\n");
        }

        void Fatal(Exception exception)
        {
            lock (writeGate)
            {
                fatalProblem ??= OcrComponents.Explain(exception);
                try { log.WriteLine($"{DateTimeOffset.UtcNow:O} Сбой проверки: {exception}"); log.Flush(); }
                catch (IOException) { /* The original failure may be a full report disk. */ }
            }
            stop.Cancel();
        }

        WriteManifest(Manifest("running"));
        try
        {
            WriteTextAtomic(Path.Combine(folder, "options.json"),
                JsonSerializer.Serialize(options with { SourceFolder = source, TemplatesFolder = templateFolder, OutputFolder = folder }, QualityFiles.Json) + "\n");
            Notice($"Только чтение. PDF: {source}. Шаблоны: {templateFolder}.");
            Notice(options.Limit is { } limit ? $"Поиск PDF; для чтения выбираются первые {limit}." : "Поиск всех PDF, без ограничения количества.");
            using (var inputs = NewWriter(Path.Combine(folder, InputList)))
            {
                foreach (var file in EnumeratePdfFiles(source, options.Recursive, warning =>
                         {
                             Interlocked.Increment(ref discoveryErrors);
                             firstDiscoveryProblem ??= warning;
                             Notice(warning);
                         }, stop.Token, Notice))
                {
                    found++;
                    if (options.Limit is null || selected < options.Limit)
                    {
                        selected++;
                        var input = new AuditInput(selected.ToString("D8", CultureInfo.InvariantCulture), Path.GetRelativePath(source, file));
                        inputs.WriteLine(JsonSerializer.Serialize(input, QualityFiles.Json));
                    }
                    if (found % 100 == 0) Notice($"Найдено PDF: {found}; выбрано: {selected}.");
                }
            }
            Notice($"Поиск завершён: найдено {found}, выбрано {selected}.");
            counts?.Invoke(0, selected);
            if (selected > 0)
            {
                stop.Token.ThrowIfCancellationRequested();
                Notice("Загрузка шаблонов.");
                foreach (var file in TemplateLibrary.ListFiles(templateFolder))
                {
                    EnsureNoReparsePath(file);
                    var sidecar = TemplateMarkupStore.PathFor(file);
                    if (File.Exists(sidecar)) EnsureNoReparsePath(sidecar);
                    templateSnapshots.Add(new(file, HashFile(file, stop.Token), sidecar,
                        File.Exists(sidecar) ? HashFile(sidecar, stop.Token) : null));
                }
                WriteTextAtomic(Path.Combine(folder, "templates.json"), JsonSerializer.Serialize(templateSnapshots, QualityFiles.Json) + "\n");
                loaded = TemplateLibrary.LoadFolder(templateFolder, stop.Token);
                templateProblems.AddRange(loaded.Where(t => t.Template is null)
                    .Select(t => $"{t.FileName}: {t.Problem}"));
                foreach (var problem in templateProblems) Notice("Шаблон пропущен: " + problem);
                var templates = loaded.Where(t => t.Template is not null).Select(t => t.Template!).ToArray();
                if (templates.Length == 0) throw new InvalidOperationException("Нет пригодных шаблонов. Проверьте PDF и сохранённые области.");
                VerifyTemplates(templateSnapshots, stop.Token);
                Notice("Проверка компонентов OCR и контрольных сумм моделей.");
                OcrComponents.ConfigureRuntime();
                var problems = OcrComponents.CheckReady();
                if (problems.Count > 0) throw new InvalidOperationException("OCR не готов: " + string.Join("; ", problems));
                var tessdata = OcrComponents.FindTessdata() ?? throw new InvalidOperationException("Нет данных Tesseract.");
                modelTessdata = tessdata;
                tesseractVersion = TesseractEngine.Version();
                modelHashes = HashModels(tessdata, stop.Token);
                workers = Math.Min(selected, options.Workers == 0 ? RunSettings.DefaultWorkers : options.Workers);
                workers = Math.Clamp(workers, 1, 8);
                WriteManifest(Manifest("running"));
                Notice($"Шаблонов: {templates.Length}. Обработчиков: {workers}. Вырезки: {(options.IncludeCrops ? "сохраняются" : "выключены")}.");
                var queue = Channel.CreateBounded<AuditInput>(new BoundedChannelOptions(workers * 2)
                {
                    SingleWriter = true, SingleReader = workers == 1, FullMode = BoundedChannelFullMode.Wait,
                    AllowSynchronousContinuations = false,
                });
                var tasks = Enumerable.Range(0, workers).Select(_ => Task.Factory.StartNew(() =>
                {
                    OcrPair? pair = null;
                    try
                    {
                        while (queue.Reader.WaitToReadAsync(stop.Token).AsTask().GetAwaiter().GetResult())
                        {
                            while (!stop.IsCancellationRequested && queue.Reader.TryRead(out var input))
                            {
                                pair ??= OcrPair.CreateReal(tessdata);
                                var outcome = ReadOne(input, source, folder, templates, pair, options.IncludeCrops, stop.Token);
                                lock (writeGate)
                                {
                                    rows.WriteLine(JsonSerializer.Serialize(outcome.Row, QualityFiles.Json));
                                    rows.Flush();
                                    processed++;
                                    if (outcome.Row.Status == "changed") sourceChanges++;
                                    if (outcome.Row.Status == "error") fileErrors++;
                                    log.WriteLine($"{DateTimeOffset.UtcNow:O} [{input.Id}] {outcome.Row.Status} {input.RelativePath}: {outcome.Row.Reason}");
                                    log.Flush();
                                    progress?.Invoke($"Прочитано {processed}/{selected}: {input.RelativePath} — {outcome.Row.Status}.");
                                    counts?.Invoke(processed, selected);
                                }
                                if (outcome.ResetEngine)
                                {
                                    pair.Dispose();
                                    pair = null;
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                    catch (Exception ex) { Fatal(ex); }
                    finally
                    {
                        try { pair?.Dispose(); }
                        catch (Exception ex) { Fatal(ex); }
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
                try
                {
                    foreach (var line in File.ReadLines(Path.Combine(folder, InputList)))
                    {
                        stop.Token.ThrowIfCancellationRequested();
                        var input = JsonSerializer.Deserialize<AuditInput>(line, QualityFiles.Json)
                            ?? throw new InvalidDataException("Повреждён список выбранных PDF.");
                        queue.Writer.WriteAsync(input, stop.Token).AsTask().GetAwaiter().GetResult();
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch (Exception ex) { Fatal(ex); }
                finally
                {
                    queue.Writer.TryComplete();
                    Task.WaitAll(tasks);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) { Fatal(ex); }
        finally
        {
            foreach (var template in loaded) template.Template?.Dispose();
        }

        // This check also runs after cancellation; it never writes a sidecar or PDF.
        try
        {
            var verified = templateSnapshots.Select(VerifyTemplateAfter).ToArray();
            WriteTextAtomic(Path.Combine(folder, "templates.json"), JsonSerializer.Serialize(verified, QualityFiles.Json) + "\n");
            if (verified.Any(t => t.Unchanged != true))
                throw new IOException(string.Join("; ", verified.Where(t => t.Unchanged != true).Select(t => t.Problem)));
        }
        catch (Exception ex) { fatalProblem ??= "Исходные шаблоны изменились или их неизменность не подтверждена: " + ex.Message; }
        if (modelHashes is not null && modelTessdata is { } modelDirectory)
        {
            try
            {
                var after = HashModels(modelDirectory, CancellationToken.None);
                if (!modelHashes.SequenceEqual(after))
                    fatalProblem ??= "Файлы моделей OCR изменились во время проверки; требуется новый запуск.";
            }
            catch (Exception ex) { fatalProblem ??= "Не удалось подтвердить неизменность моделей OCR: " + ex.Message; }
        }
        if (sourceChanges > 0) fatalProblem ??= $"Изменилось содержимое {sourceChanges} PDF во время проверки. Предложения для них исключены.";
        if (discoveryErrors > 0) fatalProblem ??= $"Не удалось полностью просмотреть исходную папку: {firstDiscoveryProblem}";
        var state = fatalProblem is not null ? "failed" : ct.IsCancellationRequested ? "stopped" : "completed";
        var summaryProblem = fatalProblem ?? (state == "stopped" ? "Проверка остановлена пользователем; сохранены завершённые записи."
            : fileErrors > 0 ? $"Файлов с ошибками чтения: {fileErrors}; подробности в files.jsonl и audit.log." : null);
        var manifest = Manifest(state, summaryProblem);
        try { WriteManifest(manifest); Notice($"Проверка {state}: записано {processed} из {selected}. Исходные PDF не переименовывались."); }
        catch (Exception ex) { manifest = manifest with { State = "failed", Problem = "Не удалось завершить запись отчёта: " + ex.Message }; }
        return manifest;
    }

    private static AuditOutcome ReadOne(AuditInput input, string source, string folder, IReadOnlyList<DocTemplate> templates,
        OcrPair pair, bool includeCrops, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var diagnostics = new List<QualityAuditEvent>();
        var timings = new SortedDictionary<string, double>(StringComparer.Ordinal);
        var file = Path.Combine(source, input.RelativePath);
        string? before = null, after = null, name = null, reason = null;
        var status = "error";
        DocumentResult? read = null;
        var reset = false;
        var reading = false;
        FileStream? guard = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            EnsureNoReparsePath(file);
            guard = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
            EnsureNoReparsePath(file);
            before = HashStream(guard, ct);
            reading = true;
            read = DocumentReader.ReadWithDiagnostics(file, templates, pair, ct, diagnostic =>
            {
                var field = diagnostic.Field;
                QualityCrop? crop = null;
                if (includeCrops && field is { CropPng.Length: > 0 })
                {
                    try { crop = SaveCrop(folder, input.Id, diagnostic.PageNumber, field); }
                    catch (Exception ex) { throw new ReportWriteException("Не удалось сохранить вырезку в папке отчёта.", ex); }
                }
                diagnostics.Add(new(diagnostic.Stage, diagnostic.PageNumber, diagnostic.Message,
                    field?.Role.ToString(), field?.Bounds, field?.First, field?.Second, crop));
            }, (phase, duration) => timings[phase] = timings.GetValueOrDefault(phase) + duration.TotalMilliseconds,
                includeDiagnosticCrops: includeCrops);
            reading = false;
            if (read.Values is { } values)
            {
                (name, reason) = FileNames.Build(values);
                status = name is null ? "refused" : "proposed";
            }
            else { status = "refused"; reason = read.Problem; }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            reason = "Проверка файла прервана пользователем.";
        }
        catch (ReportWriteException) { throw; }
        catch (Exception ex)
        {
            reason = OcrComponents.Explain(ex);
            reset = reading;
        }
        finally
        {
            if (before is not null)
            {
                try
                {
                    EnsureNoReparsePath(file);
                    after = HashFile(file, CancellationToken.None);
                    if (before != after)
                    {
                        status = "changed";
                        name = null;
                        reason = "Содержимое PDF изменилось во время чтения; результат требует повторной проверки.";
                    }
                }
                catch (Exception ex)
                {
                    status = "error";
                    name = null;
                    reason = "Не удалось подтвердить неизменность PDF после чтения: " + OcrComponents.Explain(ex);
                }
            }
            guard?.Dispose();
        }
        return new(new(input.Id, input.RelativePath, before, after, status, name, read?.Values, reason,
            read?.Template, read?.Pages, clock.Elapsed.TotalMilliseconds, read?.Trace, diagnostics, timings), reset);
    }

    internal static IEnumerable<string> EnumeratePdfFiles(string source, bool recursive, Action<string>? error,
        CancellationToken ct, Action<string>? notice = null)
    {
        var pending = new Stack<string>();
        pending.Push(source);
        while (pending.TryPop(out var path))
        {
            ct.ThrowIfCancellationRequested();
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { error?.Invoke($"Не удалось проверить «{path}»: {ex.Message}"); continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            { notice?.Invoke("Ссылка пропущена: " + path); continue; }
            if ((attributes & FileAttributes.Directory) == 0)
            {
                if (path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) yield return path;
                continue;
            }
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { error?.Invoke($"Не удалось просмотреть «{path}»: {ex.Message}"); continue; }
            Array.Sort(entries, FileOrder);
            for (var i = entries.Length - 1; i >= 0; i--)
            {
                if (!recursive)
                {
                    try { if ((File.GetAttributes(entries[i]) & FileAttributes.Directory) != 0) continue; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { error?.Invoke($"Не удалось проверить «{entries[i]}»: {ex.Message}"); continue; }
                }
                pending.Push(entries[i]);
            }
        }
    }

    private static QualityCrop SaveCrop(string folder, string id, int page, FieldDiagnostic field)
    {
        var sha = Convert.ToHexString(SHA256.HashData(field.CropPng));
        var relative = $"crops/{id}/p{page}-{field.Role}-{sha}.png";
        var path = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        EnsureNoReparsePath(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            EnsureNoReparsePath(path);
            if (HashFile(path, CancellationToken.None) != sha) throw new IOException("Вырезка уже существует с другим содержимым.");
        }
        else
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            stream.Write(field.CropPng);
        }
        return new(relative, sha);
    }

    private static IReadOnlyDictionary<string, string> HashModels(string tessdata, CancellationToken ct)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(tessdata, "*.traineddata").Order(StringComparer.Ordinal))
            result["ocr/tessdata/" + Path.GetFileName(file)] = HashFile(file, ct);
        var onnx = Path.Combine(OcrComponents.ProgramDir, "ocr", "onnx");
        foreach (var file in Directory.EnumerateFiles(onnx, "*.onnx").Order(StringComparer.Ordinal))
            result["ocr/onnx/" + Path.GetFileName(file)] = HashFile(file, ct);
        foreach (var model in new[] { OcrComponents.PaddleDetector, OcrComponents.PaddleRecognizer, OcrComponents.PaddleCyrillicRecognizer })
        {
            var dictionary = Path.Combine(OcrComponents.PaddleDir, model, "inference.yml");
            if (File.Exists(dictionary)) result[$"ocr/paddle/{model}/inference.yml"] = HashFile(dictionary, ct);
        }
        return result;
    }

    private static void VerifyTemplates(IEnumerable<TemplateSnapshot> snapshots, CancellationToken ct)
    {
        foreach (var item in snapshots)
        {
            EnsureNoReparsePath(item.File);
            if (HashFile(item.File, ct) != item.PdfSha256)
                throw new IOException("Изменился шаблон «" + item.File + "».");
            if (File.Exists(item.Sidecar)) EnsureNoReparsePath(item.Sidecar);
            var sidecarHash = File.Exists(item.Sidecar) ? HashFile(item.Sidecar, ct) : null;
            if (sidecarHash != item.SidecarSha256)
                throw new IOException("Изменилась разметка шаблона «" + item.File + "».");
        }
    }

    private static TemplateSnapshot VerifyTemplateAfter(TemplateSnapshot snapshot)
    {
        string? pdf = null, sidecar = null, problem = null;
        try
        {
            EnsureNoReparsePath(snapshot.File);
            pdf = HashFile(snapshot.File, CancellationToken.None);
            if (File.Exists(snapshot.Sidecar))
            {
                EnsureNoReparsePath(snapshot.Sidecar);
                sidecar = HashFile(snapshot.Sidecar, CancellationToken.None);
            }
            if (pdf != snapshot.PdfSha256 || sidecar != snapshot.SidecarSha256)
                problem = "Изменился шаблон или разметка «" + snapshot.File + "».";
        }
        catch (Exception ex) { problem = ex.Message; }
        return snapshot with { PdfSha256After = pdf, SidecarSha256After = sidecar, Unchanged = problem is null, Problem = problem };
    }

    private static string HashFile(string path, CancellationToken ct)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        return HashStream(file, ct);
    }

    private static string HashStream(Stream stream, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void ValidateFolders(string source, string templates, string output)
    {
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException("Не найдена исходная папка PDF: " + source);
        if (!Directory.Exists(templates)) throw new DirectoryNotFoundException("Не найдена папка шаблонов: " + templates);
        EnsureNoReparsePath(source);
        EnsureNoReparsePath(templates);
        EnsureNoReparsePath(output);
        foreach (var input in new[] { source, templates })
            if (Contains(input, output) || Contains(output, input))
                throw new ArgumentException("Папка отчёта должна находиться отдельно от исходных PDF и шаблонов.");
        if (File.Exists(output)) throw new IOException("Вместо папки отчёта указан файл.");
    }

    private static bool Contains(string parent, string child) => string.Equals(parent, child, FileNames.PathComparison) ||
        child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, FileNames.PathComparison);

    private static void EnsureNoReparsePath(string path)
    {
        for (string? current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Путь проходит через ссылку или точку повторной обработки: " + current);
        }
    }

    private static StreamWriter NewWriter(string path) => new(new FileStream(path, FileMode.CreateNew,
        FileAccess.Write, FileShare.Read), new UTF8Encoding(false));

    private static void WriteTextAtomic(string path, string content)
    {
        var directory = Path.GetDirectoryName(path)!;
        EnsureNoReparsePath(directory);
        var temporary = Path.Combine(directory, ".meta-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                output.Write(bytes);
                output.Flush();
            }
            // Replace the destination directory entry instead of truncating a possibly
            // substituted symlink/hardlink target outside the report directory.
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private sealed record AuditInput(string Id, string RelativePath);
    private sealed record AuditOutcome(QualityAuditRow Row, bool ResetEngine);
    private sealed record TemplateSnapshot(string File, string PdfSha256, string Sidecar, string? SidecarSha256,
        string? PdfSha256After = null, string? SidecarSha256After = null, bool? Unchanged = null, string? Problem = null);
    private sealed class ReportWriteException(string message, Exception inner) : IOException(message, inner);
}
