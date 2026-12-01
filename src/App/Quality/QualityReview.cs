using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using ClosedXML.Excel;
using DocumentTextRecognition.Core.Recognition;

namespace DocumentTextRecognition.Quality;

internal static class QualityReview
{
    private const string SheetName = "Проверка";
    private const int ExcelRows = 1_048_576;
    private const int FileNameColumn = 6;
    private const int ConfirmColumn = 7;
    private const int DesignationColumn = 8;
    private const int NameColumn = 9;
    private const int TypeColumn = 10;
    private const int CropColumn = 11;

    private static readonly string[] Headers =
    [
        "ID", "Путь к PDF", "Предложенное имя", "Статус", "Причина",
        "Правильное имя файла", "Подтвердить предложение", "Верное обозначение",
        "Верное наименование", "Верный тип", "Вырезки проверены (одна строка)",
        "Распознанное обозначение", "Распознанное наименование", "Распознанный тип", "SHA-256 PDF", "ID запуска",
    ];

    internal static void CreateWorkbook(string folder)
    {
        var manifest = ReadManifest(folder);
        using var book = new XLWorkbook();
        var sheet = AddSheet(book);
        var rowNumber = 2;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in QualityFiles.ReadRows(folder))
        {
            if (string.IsNullOrWhiteSpace(row.Id) || !ids.Add(row.Id))
                throw new InvalidDataException($"В журнале пустой или повторный ID «{row.Id}».");
            if (rowNumber > ExcelRows)
            {
                FormatSheet(sheet, rowNumber - 1);
                sheet = AddSheet(book);
                rowNumber = 2;
            }
            foreach (var (column, value) in References(row, manifest.RunId))
                WriteText(sheet.Cell(rowNumber, column), value);
            rowNumber++;
        }
        CheckJournalCount(manifest, ids.Count);
        FormatSheet(sheet, rowNumber - 1);

        var path = Path.Combine(folder, QualityFiles.Workbook);
        var temp = TemporaryPath(folder, ".xlsx");
        try
        {
            book.SaveAs(temp);
            // A second export must not overwrite a user's unfinished review.
            File.Move(temp, path);
        }
        finally { File.Delete(temp); }
    }

    internal static QualityScore ScoreAndArchive(string folder, string workbookPath)
    {
        if (!string.Equals(Path.GetExtension(workbookPath), ".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Выберите заполненную книгу проверки в формате XLSX.");

        // A scorer holds the run manifest until its matching feedback and archive are ready.
        var runPath = Path.Combine(folder, QualityFiles.Run);
        RejectLink(runPath);
        using var manifestFile = new FileStream(runPath, FileMode.Open, FileAccess.Read, FileShare.None);
        // Score and archive the same selected workbook while a writer cannot replace it.
        using var workbookFile = new FileStream(workbookPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var manifest = ReadManifest(manifestFile);
        var (score, decisions, fields) = ReadReview(folder, manifest, workbookFile);
        var samples = QualityFeedbackExport.Write(folder, decisions);
        score = score with { FeedbackSamples = samples };

        var scoreTemp = TemporaryPath(folder, ".json");
        var archiveTemp = TemporaryPath(folder, ".zip");
        try
        {
            var report = new
            {
                manifest.RunId, RunState = manifest.State, manifest.Found, manifest.Selected,
                Partial = manifest.Processed < manifest.Selected || manifest.State != "completed",
                score.Files, score.Reviewed, score.Correct, score.Wrong, score.Refused, score.Unreviewed,
                score.WithProposal, score.ExactRate, score.Precision, score.ProposalRate, score.FeedbackSamples,
                Fields = fields,
                ExactRateDenominator = "Reviewed",
                PrecisionDenominator = "Correct + Wrong",
                ProposalRateDenominator = "Files",
            };
            File.WriteAllText(scoreTemp, JsonSerializer.Serialize(report, QualityFiles.Json) + "\n");
            WriteArchive(folder, archiveTemp, scoreTemp, manifestFile, workbookFile, samples);
            File.Move(archiveTemp, Path.Combine(folder, QualityFiles.Archive), overwrite: true);
            File.Move(scoreTemp, Path.Combine(folder, QualityFiles.Score), overwrite: true);
            return score;
        }
        finally
        {
            File.Delete(scoreTemp);
            File.Delete(archiveTemp);
        }
    }

    private static QualityAuditManifest ReadManifest(string folder)
    {
        using var stream = File.OpenRead(Path.Combine(folder, QualityFiles.Run));
        return ReadManifest(stream);
    }

    private static QualityAuditManifest ReadManifest(Stream stream)
    {
        var manifest = JsonSerializer.Deserialize<QualityAuditManifest>(stream, QualityFiles.Json)
            ?? throw new InvalidDataException("Нет сведений о запуске проверки.");
        if (manifest.SchemaVersion != QualityFiles.SchemaVersion)
            throw new InvalidDataException("Версия журнала проверки не поддерживается.");
        if (manifest.State is not ("completed" or "stopped" or "failed"))
            throw new InvalidDataException("Дождитесь завершения или остановки проверки.");
        return manifest;
    }

    private static void CheckJournalCount(QualityAuditManifest manifest, int actual)
    {
        if (actual != manifest.Processed || actual > manifest.Selected || manifest.Selected > manifest.Found ||
            manifest.State == "completed" && actual != manifest.Selected)
            throw new InvalidDataException("Число записей в журнале не совпадает с итогами запуска.");
    }

    private static IXLWorksheet AddSheet(XLWorkbook book)
    {
        var number = book.Worksheets.Count + 1;
        var sheet = book.Worksheets.Add(number == 1 ? SheetName : $"{SheetName} {number}");
        for (var column = 0; column < Headers.Length; column++)
            WriteText(sheet.Cell(1, column + 1), Headers[column]);
        return sheet;
    }

    private static void FormatSheet(IXLWorksheet sheet, int lastRow)
    {
        double[] widths = [18, 48, 54, 17, 54, 54, 22, 25, 38, 25, 25, 25, 38, 25, 66, 36];
        for (var column = 0; column < widths.Length; column++)
            sheet.Column(column + 1).Width = widths[column];

        // Text format keeps codes, leading zeroes and filename punctuation as entered.
        sheet.Columns(FileNameColumn, CropColumn).Style.NumberFormat.Format = "@";
        sheet.Row(1).Height = 30;
        sheet.Row(1).Style.Font.Bold = true;
        sheet.Row(1).Style.Alignment.WrapText = true;
        sheet.Range(1, FileNameColumn, 1, CropColumn).Style.Fill.BackgroundColor = XLColor.LightYellow;
        sheet.SheetView.FreezeRows(1);
        sheet.Range(1, 1, lastRow, Headers.Length).SetAutoFilter();
    }

    private static (int Column, string Value)[] References(QualityAuditRow row, string runId) =>
        [(1, row.Id), (2, row.RelativePath), (3, row.SuggestedName ?? ""), (4, row.Status), (5, row.Reason ?? ""),
         (12, row.Values?.Designation ?? ""), (13, row.Values?.Name ?? ""), (14, row.Values?.Type ?? ""),
         (15, row.Sha256 ?? ""), (16, runId)];

    private static void WriteText(IXLCell cell, string value)
    {
        if (value.Length == 0) return;
        // ClosedXML treats the first apostrophe as Excel's quote prefix.
        cell.Value = value.StartsWith('\'') ? "'" + value : value;
    }

    private static string ReadText(IXLCell cell)
    {
        if (cell.HasFormula || cell.DataType is not (XLDataType.Text or XLDataType.Blank))
            throw new InvalidDataException($"В ячейке {cell.Worksheet.Name}!{cell.Address} ожидается текст без формул.");
        return cell.GetString();
    }

    private sealed record FieldScore(int Reviewed, int Correct, int Wrong, int Refused);

    private static (QualityScore Score, IReadOnlyDictionary<string, QualityReviewDecision> Decisions,
        IReadOnlyDictionary<string, FieldScore> Fields)
        ReadReview(string folder, QualityAuditManifest manifest, Stream workbookFile)
    {
        using var book = new XLWorkbook(workbookFile);
        var locations = new Dictionary<string, (IXLWorksheet Sheet, int Row)>(StringComparer.Ordinal);
        var number = 0;
        foreach (var sheet in book.Worksheets)
        {
            number++;
            var expectedSheet = number == 1 ? SheetName : $"{SheetName} {number}";
            if (sheet.Name != expectedSheet)
                throw new InvalidDataException($"Ожидается лист «{expectedSheet}» из книги проверки.");
            for (var column = 0; column < Headers.Length; column++)
            {
                if (!string.Equals(ReadText(sheet.Cell(1, column + 1)), Headers[column], StringComparison.Ordinal))
                    throw new InvalidDataException($"Заголовки листа «{sheet.Name}» изменены.");
            }
            foreach (var row in sheet.RowsUsed(XLCellsUsedOptions.Contents))
            {
                var index = row.RowNumber();
                if (index == 1) continue;
                var id = ReadText(sheet.Cell(index, 1));
                if (string.IsNullOrWhiteSpace(id) || !locations.TryAdd(id, (sheet, index)))
                    throw new InvalidDataException($"В строке {index} листа «{sheet.Name}» пустой или повторный ID.");
            }
        }
        if (number == 0)
            throw new InvalidDataException("В книге нет листа проверки.");

        var decisions = new Dictionary<string, QualityReviewDecision>(StringComparer.Ordinal);
        var fields = new Dictionary<string, FieldScore>(StringComparer.Ordinal)
        {
            ["designation"] = new(0, 0, 0, 0), ["name"] = new(0, 0, 0, 0), ["type"] = new(0, 0, 0, 0),
        };
        var total = 0;
        var correct = 0;
        var wrong = 0;
        var refused = 0;
        var offered = 0;
        foreach (var actual in QualityFiles.ReadRows(folder))
        {
            total++;
            if (!locations.Remove(actual.Id, out var place))
                throw new InvalidDataException($"В книге отсутствует ID «{actual.Id}» или он повторяется в журнале.");
            foreach (var (column, value) in References(actual, manifest.RunId))
            {
                if (!string.Equals(value, ReadText(place.Sheet.Cell(place.Row, column)), StringComparison.Ordinal))
                    throw new InvalidDataException($"Для ID «{actual.Id}» изменена колонка «{Headers[column - 1]}».");
            }
            var hasProposal = !string.IsNullOrWhiteSpace(actual.SuggestedName);
            if (hasProposal) offered++;

            var decision = ParseDecision(actual, place.Sheet, place.Row);
            if (decision is null) continue;
            decisions.Add(actual.Id, decision);
            if (decision.ExpectedFields is { } truth)
            {
                CountField(fields, "designation", truth.Designation, actual.Values?.Designation);
                CountField(fields, "name", truth.Name, actual.Values?.Name);
                CountField(fields, "type", truth.Type, actual.Values?.Type);
            }
            if (decision.ExpectedName is null) continue;
            if (!hasProposal) refused++;
            else if (string.Equals(decision.ExpectedName, NormalizeName(actual.SuggestedName!), StringComparison.Ordinal)) correct++;
            else wrong++;
        }

        CheckJournalCount(manifest, total);
        if (locations.Count > 0)
            throw new InvalidDataException($"В книге есть незнакомый ID «{locations.Keys.First()}».");

        var reviewed = correct + wrong + refused;
        return (new QualityScore(total, reviewed, correct, wrong, refused, total - reviewed, offered,
            Rate(correct, reviewed), Rate(correct, correct + wrong), Rate(offered, total) ?? 0, 0), decisions, fields);
    }

    private static void CountField(Dictionary<string, FieldScore> fields, string role, string expected, string? actual)
    {
        if (expected.Length == 0) return;
        var field = fields[role];
        field = field with { Reviewed = field.Reviewed + 1 };
        fields[role] = string.IsNullOrWhiteSpace(actual) ? field with { Refused = field.Refused + 1 }
            : string.Equals(expected, actual, StringComparison.Ordinal) ? field with { Correct = field.Correct + 1 }
            : field with { Wrong = field.Wrong + 1 };
    }

    private static double? Rate(int numerator, int denominator) =>
        denominator == 0 ? null : (double)numerator / denominator;

    private static QualityReviewDecision? ParseDecision(QualityAuditRow actual, IXLWorksheet sheet, int index)
    {
        string Text(int column) => ReadText(sheet.Cell(index, column)).Trim();
        bool Yes(int column)
        {
            var value = Text(column);
            if (value.Length == 0) return false;
            if (value.Equals("Да", StringComparison.OrdinalIgnoreCase)) return true;
            throw new InvalidDataException($"В строке {index} в колонке «{Headers[column - 1]}» введите «Да» или оставьте ячейку пустой.");
        }

        var fileName = Text(FileNameColumn);
        var confirm = Yes(ConfirmColumn);
        var designation = Text(DesignationColumn);
        var name = Text(NameColumn);
        var type = Text(TypeColumn);
        var verified = Yes(CropColumn);
        var hasManualFields = designation.Length > 0 || name.Length > 0 || type.Length > 0;
        if (confirm)
        {
            if (fileName.Length > 0)
                throw new InvalidDataException($"Для ID «{actual.Id}» выберите подтверждение предложения или ручной ввод.");
            if (string.IsNullOrWhiteSpace(actual.SuggestedName))
                throw new InvalidDataException($"Для ID «{actual.Id}» заполните правильное имя вручную. Предложения нет.");
            fileName = actual.SuggestedName;
        }
        // Canonical OCR fields may already be normalized. Only manual labels describe the pixels.
        var values = hasManualFields ? new FieldValues(designation, name, type) : null;
        if (verified && values is null)
            throw new InvalidDataException($"Для ID «{actual.Id}» заполните верные значения полей для отмеченных вырезок.");
        if (verified && (designation.Any(char.IsControl) || name.Any(char.IsControl) || type.Any(char.IsControl)))
            throw new InvalidDataException($"Для ID «{actual.Id}» метки проверенных вырезок должны быть однострочными.");
        if (fileName.Length == 0 && values is null) return null;
        return new QualityReviewDecision(actual.Id, fileName.Length == 0 ? null : NormalizeName(fileName), values, verified);
    }

    private static string NormalizeName(string value)
    {
        var name = value.Trim();
        if (name.Length == 0 || name.Any(char.IsControl) ||
            name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
            name is "." or ".." || name.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Ожидается имя PDF без пути. Получено «{value}».");
        return name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? name : name + ".pdf";
    }

    private static string TemporaryPath(string folder, string extension) =>
        Path.Combine(folder, $".review-{Guid.NewGuid():N}{extension}");

    private static void WriteArchive(string folder, string target, string score, Stream manifest, Stream workbook, int feedbackCount)
    {
        using var archive = ZipFile.Open(target, ZipArchiveMode.Create);
        CopyEntry(archive, QualityFiles.Run, manifest);
        foreach (var file in new[] { QualityFiles.Rows, "templates.json", "audit.log" })
        {
            var path = Path.Combine(folder, file);
            if (file is "templates.json" or "audit.log" && !File.Exists(path)) continue;
            RejectLink(path);
            archive.CreateEntryFromFile(path, file);
        }
        archive.CreateEntryFromFile(score, QualityFiles.Score);
        CopyEntry(archive, QualityFiles.Workbook, workbook);

        var feedback = Path.Combine(folder, QualityFiles.Feedback);
        if (feedbackCount == 0) return;
        archive.CreateEntryFromFile(feedback, QualityFiles.Feedback);
        var added = new Dictionary<string, string>(StringComparer.Ordinal);
        var count = 0;
        foreach (var line in File.ReadLines(feedback))
        {
            var sample = JsonSerializer.Deserialize<QualityFeedbackSample>(line, QualityFiles.Json);
            if (sample is not { Verified: true, SingleLine: true })
                throw new InvalidDataException("В журнале обучения есть неподтверждённая вырезка.");
            AddVerifiedCrop(folder, archive, sample.Crop, added);
            count++;
        }
        if (count != feedbackCount)
            throw new InvalidDataException("Число вырезок в журнале обучения изменилось.");
    }

    private static void CopyEntry(ZipArchive archive, string file, Stream source)
    {
        source.Position = 0;
        using var entry = archive.CreateEntry(file).Open();
        source.CopyTo(entry);
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Журнал «{Path.GetFileName(path)}» находится по ссылке.");
    }

    private static void AddVerifiedCrop(string folder, ZipArchive archive, QualityCrop crop,
        Dictionary<string, string> added)
    {
        var entry = crop.File;
        if (added.TryGetValue(entry, out var sha))
        {
            if (!string.Equals(sha, crop.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Разные контрольные суммы для вырезки «{entry}».");
            return;
        }

        var path = QualityFeedbackExport.ResolveCrop(folder, crop);
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> signature = stackalloc byte[8];
        source.ReadExactly(signature);
        if (!signature.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new InvalidDataException($"Файл вырезки «{entry}» не является PNG.");
        source.Position = 0;
        if (!Convert.ToHexString(SHA256.HashData(source)).Equals(crop.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Файл вырезки «{entry}» изменён.");
        source.Position = 0;
        using var target = archive.CreateEntry(entry).Open();
        source.CopyTo(target);
        added.Add(entry, crop.Sha256);
    }
}
