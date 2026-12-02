using System.IO.Compression;
using System.Text.Json;
using ClosedXML.Excel;
using DocumentTextRecognition.Core.Recognition;
using DocumentTextRecognition.Quality;

namespace DocumentTextRecognition.AppTests;

public sealed class FileNameVerificationExportTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("dtr-name-export-").FullName;
    private const string SourceSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Name = "АБВГ.123456.001 Ёмкость PACE Спецификация.pdf";

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static FileNameVerificationRow Row(string id, string original, string? suggested,
        string? reason = null, FileNameReview? review = null) =>
        new(new QualityAuditRow(id, original, SourceSha, SourceSha, suggested is null ? "refused" : "proposed",
            suggested, suggested is null ? null : new FieldValues("АБВГ.123456.001", "Ёмкость PACE", "Спецификация"),
            reason, null, null, 0, null, []), review);

    [Fact]
    public void Workbook_keeps_every_status_and_literal_name_in_exact_three_columns_with_field_details()
    {
        FileNameVerificationRow[] rows =
        [
            Row("match", Name, Name),
            Row("difference", "nested/" + Name, Name.Replace("Ё", "Е"), "Есть расхождения"),
            Row("refused", "'=scan.pdf", null, "=Низкая уверенность"),
            Row("review", "=scan.pdf", Name, "Причина OCR", new(FileNameReviewCause.FileName, Name)),
            Row("unreadable", "Нечитаемый.pdf", null, review: new(FileNameReviewCause.Unreadable, null)),
        ];
        var path = Path.Combine(_folder, "names.xlsx");

        FileNameVerificationExport.Workbook(path, rows);

        using var book = new XLWorkbook(path);
        var sheet = book.Worksheet("Проверка");
        Assert.Equal(new[] { "Имя файла", "Результат OCR", "Результат" },
            Enumerable.Range(1, 3).Select(c => sheet.Cell(1, c).GetString()));
        Assert.Equal(3, sheet.LastColumnUsed()!.ColumnNumber());
        Assert.Equal(rows.Length + 1, sheet.LastRowUsed()!.RowNumber());
        for (var index = 0; index < rows.Length; index++)
        {
            Assert.Equal(rows[index].OriginalName, sheet.Cell(index + 2, 1).GetString());
            Assert.Equal(rows[index].OcrName ?? "", sheet.Cell(index + 2, 2).GetString());
            Assert.Contains(rows[index].Result, sheet.Cell(index + 2, 3).GetString());
            Assert.False(sheet.Cell(index + 2, 1).HasFormula);
            Assert.False(sheet.Cell(index + 2, 2).HasFormula);
            Assert.False(sheet.Cell(index + 2, 3).HasFormula);
        }
        Assert.Contains(Name, sheet.Cell(5, 3).GetString());
        Assert.Contains("Причина OCR", sheet.Cell(5, 3).GetString());
        Assert.True(sheet.AutoFilter.IsEnabled);
        Assert.Equal(1, sheet.SheetView.SplitRow);
        Assert.True(sheet.Cell(2, 1).Style.Alignment.WrapText);
        Assert.Equal("nested/" + Name, sheet.Cell(3, 1).GetComment().Text);

        var fields = book.Worksheet("Поля");
        Assert.Equal(rows.Sum(row => row.Fields.Count) + 1, fields.LastRowUsed()!.RowNumber());
        Assert.Equal("Путь к файлу", fields.Cell(1, 6).GetString());
        Assert.Equal("Ёмкость PACE", fields.Cell(3, 4).GetString());
        Assert.Equal("nested/" + Name, fields.Cell(5, 6).GetString());
        Assert.True(fields.AutoFilter.IsEnabled);
        Assert.Equal(1, fields.SheetView.SplitRow);
    }

    [Fact]
    public void Filename_confirmation_alone_exports_no_learning_labels_or_unapproved_images()
    {
        FileNameVerificationRow[] rows =
        [Row("review", "Старое имя.pdf", Name, review: new(FileNameReviewCause.FileName, Name)), Row("unreviewed", Name, Name)];
        File.WriteAllText(Path.Combine(_folder, "original.pdf"), "private original");
        Directory.CreateDirectory(Path.Combine(_folder, "crops"));
        File.WriteAllText(Path.Combine(_folder, "crops", "unapproved.png"), "must not be exported");
        File.WriteAllLines(Path.Combine(_folder, QualityFiles.Rows), rows.Select(row => JsonSerializer.Serialize(row.Audit, QualityFiles.Json)));
        File.WriteAllText(Path.Combine(_folder, QualityFiles.Run), JsonSerializer.Serialize(
            new QualityAuditManifest(1, "run", "1.0", DateTimeOffset.UtcNow, "completed", 2, 2, 2, 1, false, 1), QualityFiles.Json));
        File.WriteAllText(Path.Combine(_folder, "audit.log"), "diagnostic journal");
        var path = Path.Combine(_folder, "learning.zip");

        Assert.Equal(0, FileNameVerificationExport.Archive(path, _folder, rows));

        using var zip = ZipFile.OpenRead(path);
        Assert.Equal(new[] { FileNameVerificationExport.WorkbookName, QualityFiles.Feedback, "filename-review.jsonl",
                QualityFiles.Run, QualityFiles.Rows, "audit.log" }.Order(StringComparer.Ordinal),
            zip.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
        using (var text = new StreamReader(zip.GetEntry(QualityFiles.Feedback)!.Open()))
            Assert.Equal("", text.ReadToEnd());
        using (var text = new StreamReader(zip.GetEntry("filename-review.jsonl")!.Open()))
        {
            using var review = JsonDocument.Parse(text.ReadLine()!);
            Assert.Equal(Name, review.RootElement.GetProperty("confirmedName").GetString());
            Assert.Equal("FileName", review.RootElement.GetProperty("cause").GetString());
            Assert.Null(text.ReadLine());
        }
        using var workbookBytes = new MemoryStream();
        using (var input = zip.GetEntry(FileNameVerificationExport.WorkbookName)!.Open()) input.CopyTo(workbookBytes);
        workbookBytes.Position = 0;
        using var book = new XLWorkbook(workbookBytes);
        Assert.Equal(rows.Length + 1, book.Worksheet("Проверка").LastRowUsed()!.RowNumber());
        Assert.Contains(Name, book.Worksheet("Проверка").Cell(2, 3).GetString());
        Assert.True(File.Exists(Path.Combine(_folder, "original.pdf")));
    }

    [Fact]
    public void Failed_workbook_or_archive_export_preserves_previous_target_and_removes_temporary_files()
    {
        var workbook = Path.Combine(_folder, "existing.xlsx");
        var archive = Path.Combine(_folder, "existing.zip");
        File.WriteAllText(workbook, "previous workbook");
        File.WriteAllText(archive, "previous archive");
        var rows = new[] { Row("long", Name, Name, new string('x', 32_768)) };

        Assert.Throws<InvalidDataException>(() => FileNameVerificationExport.Workbook(workbook, rows));
        Assert.Throws<InvalidDataException>(() => FileNameVerificationExport.Archive(archive, _folder, rows));

        Assert.Equal("previous workbook", File.ReadAllText(workbook));
        Assert.Equal("previous archive", File.ReadAllText(archive));
        Assert.Empty(Directory.GetFiles(_folder, ".filename-export-*"));
    }
}
