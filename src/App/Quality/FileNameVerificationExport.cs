using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;

namespace DocumentTextRecognition.Quality;

internal static class FileNameVerificationExport
{
    internal const string WorkbookName = "Проверка имён.xlsx";
    private const int ExcelRows = 1_048_576;
    private const int ExcelText = 32_767;
    private const int MaxCropBytes = 32 * 1024 * 1024;

    internal static void Workbook(string path, IReadOnlyList<FileNameVerificationRow> rows)
    {
        ValidateExtension(path, ".xlsx");
        var temporary = Temporary(path, ".xlsx");
        try
        {
            using var book = new XLWorkbook();
            var main = NewSheet(book, "Проверка", ["Имя файла", "Результат OCR", "Результат"]);
            var line = 2;
            foreach (var row in rows)
            {
                if (line > ExcelRows)
                {
                    Format(main, line - 1, [62, 62, 74]);
                    main = NewSheet(book, "Проверка", ["Имя файла", "Результат OCR", "Результат"]);
                    line = 2;
                }
                Text(main.Cell(line, 1), row.OriginalName);
                Text(main.Cell(line, 2), row.OcrName ?? "");
                Text(main.Cell(line, 3), Result(row));
                AddPath(main.Cell(line, 1), row.Audit.RelativePath);
                line++;
            }
            Format(main, line - 1, [62, 62, 74]);

            var fields = NewSheet(book, "Поля", ["Имя файла", "Поле", "В имени файла", "Результат OCR", "Результат", "Путь к файлу"]);
            line = 2;
            foreach (var row in rows)
            foreach (var field in row.Fields)
            {
                if (line > ExcelRows)
                {
                    Format(fields, line - 1, [62, 24, 46, 46, 66, 64]);
                    fields = NewSheet(book, "Поля", ["Имя файла", "Поле", "В имени файла", "Результат OCR", "Результат", "Путь к файлу"]);
                    line = 2;
                }
                Text(fields.Cell(line, 1), row.OriginalName);
                Text(fields.Cell(line, 2), field.Label);
                Text(fields.Cell(line, 3), field.InFileName ?? "");
                Text(fields.Cell(line, 4), field.InOcr ?? "");
                Text(fields.Cell(line, 5), field.Result);
                Text(fields.Cell(line, 6), row.Audit.RelativePath);
                line++;
            }
            Format(fields, line - 1, [62, 24, 46, 46, 66, 64]);
            book.SaveAs(temporary);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal static int Archive(string path, string folder, IReadOnlyList<FileNameVerificationRow> rows)
    {
        ValidateExtension(path, ".zip");
        rows = rows.Select(row => row.Review is { } review
            ? row with { Review = review with { TrainingFields = review.TrainingFields?.ToArray() } } : row).ToArray();
        // These immutable records are the user's explicit per-field approvals. The
        // suggested or confirmed complete filename never supplies a training label.
        var samples = Samples(folder, rows);
        var temporary = Temporary(path, ".zip");
        var workbook = Temporary(path, ".xlsx");
        try
        {
            Workbook(workbook, rows);
            using (var archive = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                archive.CreateEntryFromFile(workbook, WorkbookName);
                using (var stream = archive.CreateEntry(QualityFiles.Feedback).Open())
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                    foreach (var sample in samples)
                        writer.WriteLine(JsonSerializer.Serialize(sample, QualityFiles.Json));
                using (var stream = archive.CreateEntry("filename-review.jsonl").Open())
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                    foreach (var row in rows.Where(r => r.Review is not null))
                        writer.WriteLine(JsonSerializer.Serialize(new
                        {
                            schemaVersion = QualityFiles.SchemaVersion, row.Audit.Id,
                            SourceDocumentSha256 = row.Audit.Sha256, row.OriginalName, row.OcrName,
                            row.AutomaticResult, row.Result, row.Reason,
                            Cause = row.Review!.Cause.ToString(), row.Review.ConfirmedName,
                        }, QualityFiles.Json));

                var added = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var sample in samples)
                {
                    if (added.TryGetValue(sample.Crop.File, out var known))
                    {
                        if (known != sample.Crop.File)
                            throw new InvalidDataException("В архиве вырезки отличаются только регистром пути.");
                        continue;
                    }
                    var crop = sample.Crop;
                    var source = QualityFeedbackExport.ResolveCrop(folder, crop);
                    using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (input.Length > MaxCropBytes)
                        throw new InvalidDataException($"Слишком большая вырезка «{crop.File}».");
                    var bytes = new byte[checked((int)input.Length)];
                    input.ReadExactly(bytes);
                    if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(crop.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Вырезка «{crop.File}» изменилась после проверки.");
                    ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
                    if (bytes.Length < signature.Length || !bytes.AsSpan(0, signature.Length).SequenceEqual(signature))
                        throw new InvalidDataException("Подтверждённая вырезка не является PNG.");
                    using var entry = archive.CreateEntry(crop.File).Open();
                    entry.Write(bytes);
                    added.Add(crop.File, crop.File);
                }

                foreach (var file in new[] { QualityFiles.Run, QualityFiles.Rows, "audit.log" })
                {
                    var source = Path.Combine(folder, file);
                    if (!File.Exists(source)) continue;
                    if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException($"Журнал «{file}» находится по ссылке.");
                    using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var entry = archive.CreateEntry(file).Open();
                    input.CopyTo(entry);
                }
            }
            File.Move(temporary, path, overwrite: true);
            return samples.Count;
        }
        finally
        {
            File.Delete(temporary);
            File.Delete(workbook);
        }
    }

    private static IReadOnlyList<QualityFeedbackSample> Samples(string folder, IReadOnlyList<FileNameVerificationRow> rows)
    {
        var samples = new List<QualityFeedbackSample>();
        var unique = new HashSet<(string Document, string Role, string Image, string Truth)>();
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (row.Review is not { TrainingFields: { } approved } review ||
                review.Cause is not (FileNameReviewCause.Ocr or FileNameReviewCause.FileName or FileNameReviewCause.Both) ||
                row.Audit.Sha256 is not { } source || !IsSha256(source) ||
                !source.Equals(row.Audit.Sha256After, StringComparison.OrdinalIgnoreCase))
                continue;
            FileNameVerificationCrops.ValidateTrainingFields(folder, row.Audit, approved, CancellationToken.None);
            foreach (var field in approved)
            {
                if (field.Role is not ("Designation" or "Name" or "Type") ||
                    !row.Audit.Diagnostics.Any(d => d.Role == field.Role))
                    throw new InvalidDataException("Подтверждённое поле отсутствует в диагностике исходного документа.");
                var truth = field.Truth;
                if (string.IsNullOrWhiteSpace(truth) || truth.Length > 4096 || truth != truth.Trim() ||
                    truth.Any(c => char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format or
                        UnicodeCategory.Surrogate or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
                    throw new InvalidDataException("Для обучения нужна подтверждённая непустая строка без переноса.");
                var crop = field.Crop;
                if (!IsSha256(crop.Sha256))
                    throw new InvalidDataException("Нет полной контрольной суммы подтверждённой вырезки.");
                if (labels.TryGetValue(crop.Sha256, out var label) && label != truth)
                    throw new InvalidDataException("Одна вырезка подтверждена с разными текстами.");
                labels[crop.Sha256] = truth;
                if (paths.TryGetValue(crop.File, out var hash) && !hash.Equals(crop.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Для одной вырезки указаны разные контрольные суммы.");
                paths[crop.File] = crop.Sha256;
                if (unique.Add((source.ToUpperInvariant(), field.Role, crop.Sha256.ToUpperInvariant(), truth)))
                    samples.Add(new(QualityFiles.SchemaVersion, true, source, field.Role, truth, true, crop));
            }
        }
        return samples;
    }

    private static string Result(FileNameVerificationRow row)
    {
        var result = string.IsNullOrWhiteSpace(row.Reason) || row.Result.Contains(row.Reason, StringComparison.Ordinal)
            ? row.Result : row.Result + "\n" + row.Reason;
        if (row.Review?.ConfirmedName is { Length: > 0 } confirmed)
            result += "\nПодтверждённое имя: " + confirmed;
        return result;
    }

    private static IXLWorksheet NewSheet(XLWorkbook book, string name, string[] headers)
    {
        var suffix = book.Worksheets.Count(s => s.Name == name || s.Name.StartsWith(name + " ", StringComparison.Ordinal));
        var sheet = book.AddWorksheet(suffix == 0 ? name : $"{name} {suffix + 1}");
        for (var index = 0; index < headers.Length; index++) Text(sheet.Cell(1, index + 1), headers[index]);
        return sheet;
    }

    private static void Format(IXLWorksheet sheet, int lastRow, double[] widths)
    {
        for (var index = 0; index < widths.Length; index++) sheet.Column(index + 1).Width = widths[index];
        sheet.Columns(1, widths.Length).Style.NumberFormat.Format = "@";
        sheet.Columns(1, widths.Length).Style.Alignment.WrapText = true;
        sheet.Columns(1, widths.Length).Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;
        sheet.Row(1).Style.Font.Bold = true;
        sheet.Row(1).Style.Fill.BackgroundColor = XLColor.LightBlue;
        sheet.Row(1).Height = 30;
        if (lastRow > 1) sheet.Rows(2, lastRow).Height = 42;
        sheet.SheetView.FreezeRows(1);
        sheet.Range(1, 1, lastRow, widths.Length).SetAutoFilter();
    }

    private static void AddPath(IXLCell cell, string relativePath)
    {
        if (relativePath.IndexOfAny(['/', '\\']) >= 0 && relativePath.Length <= ExcelText)
            cell.GetComment().AddText(relativePath);
    }

    private static void Text(IXLCell cell, string value)
    {
        if (value.Length > ExcelText)
            throw new InvalidDataException("Текст результата превышает размер ячейки Excel.");
        // Assign text, never formulas, preserving an actual leading apostrophe too.
        cell.Value = value.StartsWith('\'') ? "'" + value : value;
    }

    private static string Temporary(string path, string extension)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $".filename-export-{Guid.NewGuid():N}{extension}");
    }

    private static void ValidateExtension(string path, string expected)
    {
        if (!Path.GetExtension(path).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Укажите файл {expected}.");
    }

    private static bool IsSha256(string hash) => hash.Length == 64 && hash.All(Uri.IsHexDigit);

}
