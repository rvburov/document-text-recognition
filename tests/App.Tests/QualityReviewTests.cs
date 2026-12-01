using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using ClosedXML.Excel;
using DocumentTextRecognition.Core.Recognition;
using DocumentTextRecognition.Quality;

namespace DocumentTextRecognition.AppTests;

public sealed class QualityReviewTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dtr-quality-" + Guid.NewGuid().ToString("N"));
    private const string SourceSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    public QualityReviewTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Workbook => Path.Combine(_folder, QualityFiles.Workbook);

    private static QualityAuditRow Row(string id, string? proposal, params QualityAuditEvent[] events) =>
        new(id, $"{id}.pdf", SourceSha, SourceSha, proposal is null ? "refused" : "proposed",
            proposal, proposal is null ? null : new FieldValues("КЛМН.123456.001", "МодульPACE", "Спецификация"),
            proposal is null ? "Нет подтверждения" : null, null, null, 0, null, events);

    private void WriteRun(IEnumerable<QualityAuditRow> rows, string state = "completed", int? selected = null)
    {
        var count = 0;
        using (var log = File.CreateText(Path.Combine(_folder, QualityFiles.Rows)))
        {
            foreach (var row in rows)
            {
                log.WriteLine(JsonSerializer.Serialize(row, QualityFiles.Json));
                count++;
            }
        }
        var total = selected ?? count;
        var manifest = new QualityAuditManifest(QualityFiles.SchemaVersion, "run-abc", "1.4.0", DateTimeOffset.UtcNow,
            state, total, total, count, 1, true, 0);
        File.WriteAllText(Path.Combine(_folder, QualityFiles.Run), JsonSerializer.Serialize(manifest, QualityFiles.Json));
    }

    private void Edit(Action<IXLWorksheet> action)
    {
        using var book = new XLWorkbook(Workbook);
        action(book.Worksheet("Проверка"));
        book.Save();
    }

    [Fact]
    public void Scores_by_ordinal_id_and_preserves_script_case_and_yo()
    {
        WriteRun([
            Row("000001", "КЛМН.001 ёмкость.pdf"),
            Row("000002", "AБВГ.002 МодульPACE.pdf"),
            Row("000003", "КЛМН.003 ЁМКОСТЬ.pdf"),
            Row("000004", null),
            Row("000005", "КЛМН.005 Щётка.pdf"),
            Row("000006", "КЛМН.123456.001 МодульPACE Спецификация.pdf"),
            Row("000007", "КЛМН.007 Ящик.pdf"),
        ]);
        QualityReview.CreateWorkbook(_folder);
        Edit(sheet =>
        {
            Assert.Equal("000001", sheet.Cell(2, 1).GetString());
            sheet.Cell(2, 6).Value = "  КЛМН.001 ёмкость  ";
            sheet.Cell(3, 6).Value = "АБВГ.002 МодульPACE.pdf";
            sheet.Cell(4, 6).Value = "КЛМН.003 ЕМКОСТЬ.pdf";
            sheet.Cell(5, 6).Value = "КЛМН.004 Запас";
            sheet.Cell(7, 7).Value = "Да";
            sheet.Cell(8, 6).Value = "КЛМН.007 ящик.pdf";

            // Sorting or moving rows does not alter which document the reviewer labelled.
            var first = Enumerable.Range(1, 16).Select(c => sheet.Cell(2, c).Value).ToArray();
            for (var column = 1; column <= first.Length; column++)
            {
                sheet.Cell(2, column).Value = sheet.Cell(3, column).Value;
                sheet.Cell(3, column).Value = first[column - 1];
            }
        });

        var score = QualityReview.ScoreAndArchive(_folder, Workbook);

        Assert.Equal(new QualityScore(7, 6, 2, 3, 1, 1, 6, 2d / 6, 2d / 5, 6d / 7, 0), score);
    }

    [Fact]
    public void Literal_formula_like_and_quoted_references_round_trip()
    {
        WriteRun([Row("000001", "=detal.pdf") with { RelativePath = "'=scan.pdf", Reason = "=A1" }]);
        QualityReview.CreateWorkbook(_folder);
        Edit(sheet =>
        {
            Assert.Equal("'=scan.pdf", sheet.Cell(2, 2).GetString());
            Assert.Equal("=detal.pdf", sheet.Cell(2, 3).GetString());
            Assert.False(sheet.Cell(2, 3).HasFormula);
            Assert.Equal("=A1", sheet.Cell(2, 5).GetString());
            sheet.Cell(2, 6).Value = "=detal";
            Assert.False(sheet.Cell(2, 6).HasFormula);
        });
        Assert.Equal(1, QualityReview.ScoreAndArchive(_folder, Workbook).Correct);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("unknown")]
    [InlineData("proposal")]
    [InlineData("hash")]
    [InlineData("run")]
    [InlineData("formula")]
    public void Rejects_changed_references_or_formula_truth(string change)
    {
        WriteRun([Row("first", "Плата.pdf"), Row("second", "Корпус.pdf")]);
        QualityReview.CreateWorkbook(_folder);
        Edit(sheet =>
        {
            switch (change)
            {
                case "duplicate": sheet.Cell(3, 1).Value = "first"; break;
                case "unknown": sheet.Cell(3, 1).Value = "other"; break;
                case "proposal": sheet.Cell(2, 3).Value = "Иное.pdf"; break;
                case "hash": sheet.Cell(2, 15).Value = new string('0', 64); break;
                case "run": sheet.Cell(2, 16).Value = "another-run"; break;
                case "formula": sheet.Cell(2, 6).FormulaA1 = "\"Плата.pdf\""; break;
            }
        });

        Assert.Throws<InvalidDataException>(() => QualityReview.ScoreAndArchive(_folder, Workbook));
        Assert.False(File.Exists(Path.Combine(_folder, QualityFiles.Score)));
        Assert.False(File.Exists(Path.Combine(_folder, QualityFiles.Archive)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Archive_contains_only_the_review_and_human_verified_png_labels(bool confirmName)
    {
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l14AAAAASUVORK5CYII=");
        var path = Path.Combine(_folder, "crops", "a");
        Directory.CreateDirectory(path);
        File.WriteAllBytes(Path.Combine(path, "name.png"), png);
        File.WriteAllBytes(Path.Combine(path, "unverified.png"), png);
        File.WriteAllText(Path.Combine(_folder, "original.pdf"), "private original");
        File.WriteAllText(Path.Combine(_folder, "templates.json"), "[]");
        File.WriteAllText(Path.Combine(_folder, "audit.log"), "audit log");
        var sha = Convert.ToHexString(SHA256.HashData(png));
        var offered = Row("a", "КЛМН.123456.001 МодульPACE Е Спецификация.pdf",
            new QualityAuditEvent("OCR", 1, "", "Name", Crop: new QualityCrop("crops/a/name.png", sha))) with
            { Values = new FieldValues("КЛМН.123456.001", "МодульPACE Е", "Спецификация") };
        var unread = Row("b", null,
            new QualityAuditEvent("OCR", 1, "", "Name", Crop: new QualityCrop("crops/a/unverified.png", sha)));
        WriteRun([offered, unread]);
        QualityReview.CreateWorkbook(_folder);
        Edit(sheet =>
        {
            if (confirmName) sheet.Cell(2, 7).Value = "Да";
            sheet.Cell(2, 9).Value = "МодульPACE Ё";
            sheet.Cell(2, 11).Value = "Да";
        });
        var score = QualityReview.ScoreAndArchive(_folder, Workbook);

        Assert.Equal(confirmName ? 1 : 0, score.Reviewed);
        Assert.Equal(confirmName ? 1 : 0, score.Correct);
        Assert.Equal(1, score.FeedbackSamples);
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(_folder, QualityFiles.Score)));
        Assert.Equal(1, report.RootElement.GetProperty("fields").GetProperty("name").GetProperty("wrong").GetInt32());
        using var zip = ZipFile.OpenRead(Path.Combine(_folder, QualityFiles.Archive));
        Assert.Equal(new[] { QualityFiles.Run, QualityFiles.Rows, QualityFiles.Score, QualityFiles.Workbook,
            QualityFiles.Feedback, "crops/a/name.png", "templates.json", "audit.log" }.Order(StringComparer.Ordinal),
            zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        using var feedback = new StreamReader(zip.GetEntry(QualityFiles.Feedback)!.Open());
        var sample = JsonSerializer.Deserialize<QualityFeedbackSample>(feedback.ReadLine()!, QualityFiles.Json)!;
        Assert.Equal(("МодульPACE Ё", "Name", SourceSha, true), (sample.Truth, sample.Role, sample.SourceDocumentSha256, sample.Verified));
    }

    [Fact]
    public void Confirming_filename_does_not_certify_normalized_ocr_fields_as_training_text()
    {
        WriteRun([Row("one", "Плата.pdf")]);
        QualityReview.CreateWorkbook(_folder);
        Edit(sheet => sheet.Cell(2, 7).Value = "Да");
        Assert.Equal(0, QualityReview.ScoreAndArchive(_folder, Workbook).FeedbackSamples);

        Edit(sheet => sheet.Cell(2, 11).Value = "Да");
        Assert.Throws<InvalidDataException>(() => QualityReview.ScoreAndArchive(_folder, Workbook));
    }

    [Fact]
    public void Stopped_run_uses_processed_subset_and_marks_the_score_partial()
    {
        WriteRun([Row("one", "Плата.pdf")], "stopped", selected: 80);
        QualityReview.CreateWorkbook(_folder);

        var score = QualityReview.ScoreAndArchive(_folder, Workbook);

        Assert.Equal(1, score.Files);
        Assert.Equal(0, score.Reviewed);
        Assert.Null(score.ExactRate);
        Assert.Null(score.Precision);
        Assert.Equal(1d, score.ProposalRate);
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(_folder, QualityFiles.Score)));
        Assert.True(report.RootElement.GetProperty("partial").GetBoolean());
        Assert.Equal(80, report.RootElement.GetProperty("selected").GetInt32());
    }

    [Fact]
    public void Review_reaches_past_eight_thousand_rows_and_never_overwrites_user_input()
    {
        WriteRun(Enumerable.Range(1, 8001).Select(i => Row($"{i:D5}", $"Плата {i}.pdf")));
        QualityReview.CreateWorkbook(_folder);
        Edit(sheet =>
        {
            Assert.Equal("08001", sheet.Cell(8002, 1).GetString());
            sheet.Cell(8002, 6).Value = "Плата 8001";
        });

        Assert.Throws<IOException>(() => QualityReview.CreateWorkbook(_folder));
        var score = QualityReview.ScoreAndArchive(_folder, Workbook);

        Assert.Equal(8001, score.Files);
        Assert.Equal(8000, score.Unreviewed);
        Assert.Equal(1, score.Correct);
    }
}
