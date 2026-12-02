using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DocumentTextRecognition.Quality;
using DocumentTextRecognition.Tests.Samples;

namespace DocumentTextRecognition.AppTests;

public sealed class FileNameVerificationCropsTests
{
    [OcrTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task On_demand_images_match_the_actual_audit_and_only_explicit_individual_labels_export(bool combined)
    {
        using var work = new Workbench();
        var form = combined ? FormKind.DrawingA3 : FormKind.Drawing;
        work.AddTemplate("Сборочный чертеж", form, combined ? Marking.Combined : Marking.Separate);
        var source = work.AddDocument("original.pdf", form, combined ? "ПРМД.301261.010" : "ЮИЛГ.461411.123",
            combined ? "Рама сварная" : "Корпус", new ScanOptions { Dpi = 250 }, docType: "Сборочный чертеж");
        var originalSource = File.ReadAllBytes(source);
        var report = Path.Combine(work.Root, "Отчёт");
        var result = QualityAuditRunner.Run(new(work.Source, work.Templates, report, false, null, 1, true), CancellationToken.None);
        Assert.True(result.State == "completed", result.Problem);
        var audit = Assert.Single(QualityFiles.ReadRows(report));
        var auditBytes = File.ReadAllBytes(Path.Combine(report, QualityFiles.Rows));
        Assert.Contains(audit.Diagnostics, d => d.Crop is not null);

        var images = await FileNameVerificationCrops.LoadAsync(report, audit);
        Assert.NotEmpty(images);
        foreach (var image in images)
        {
            var recorded = audit.Diagnostics.Where(d => d.Page == image.Page && d.Role == image.Role && d.Bounds == image.Bounds && d.Crop is not null);
            Assert.Contains(recorded, d => d.Crop!.Sha256 == image.Crop.Sha256);
        }
        Assert.Equal(images, await FileNameVerificationCrops.LoadAsync(report, audit));
        Assert.Equal(originalSource, File.ReadAllBytes(source));
        Assert.Equal(auditBytes, File.ReadAllBytes(Path.Combine(report, QualityFiles.Rows)));

        if (combined)
        {
            var image = Assert.Single(images);
            Assert.Equal("Combined", image.Role);
            Assert.False(image.CanTeach);
            Assert.Throws<InvalidDataException>(() => FileNameVerificationCrops.ValidateTrainingFields(report, audit,
                [new("Name", "Корпус", image.Crop)]));
            Assert.Throws<InvalidDataException>(() => FileNameVerificationCrops.ValidateTrainingFields(report, audit,
                [new("Combined", "ЮИЛГ.461411.123 Корпус", image.Crop)]));
            return;
        }

        var name = Assert.Single(images, i => i.Role == "Name");
        Assert.True(name.CanTeach, name.Problem);
        var fields = new[] { new FileNameTrainingField("Name", "Корпус", name.Crop) };
        FileNameVerificationCrops.ValidateLiveTrainingFields(report, audit, fields);
        Assert.Throws<InvalidDataException>(() => FileNameVerificationCrops.ValidateTrainingFields(report, audit,
            [new("Designation", "ЮИЛГ.461411.123", name.Crop)]));

        // Approved immutable images stay valid after employees rename a PDF or edit templates.
        var moved = Path.Combine(work.Source, "renamed.pdf");
        File.Move(source, moved);
        File.AppendAllText(Directory.GetFiles(work.Templates, "*.pdf")[0], "changed after review");
        FileNameVerificationCrops.ValidateTrainingFields(report, audit, fields);
        Assert.ThrowsAny<IOException>(() => FileNameVerificationCrops.ValidateLiveTrainingFields(report, audit, fields));

        var reviewed = new FileNameVerificationRow(audit, new(FileNameReviewCause.Ocr, "Подтвержденное имя.pdf", fields));
        var archive = Path.Combine(work.Root, "reviewed.zip");
        Assert.Equal(1, FileNameVerificationExport.Archive(archive, report, [reviewed]));
        using (var zip = ZipFile.OpenRead(archive))
        {
            var entry = zip.GetEntry(QualityFiles.Feedback)!;
            using var text = new StreamReader(entry.Open());
            var sample = JsonSerializer.Deserialize<QualityFeedbackSample>(Assert.Single(text.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries)), QualityFiles.Json)!;
            Assert.Equal("Корпус", sample.Truth);
            Assert.Equal("Name", sample.Role);
            Assert.True(sample.Verified && sample.SingleLine);
            Assert.Equal(name.Crop.Sha256, Convert.ToHexString(SHA256.HashData(Read(zip.GetEntry(name.Crop.File)!))));
            Assert.DoesNotContain(zip.Entries, e => e.FullName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
        }
        var existingArchive = File.ReadAllBytes(archive);
        var imagePath = QualityFeedbackExport.ResolveCrop(report, name.Crop);
        File.WriteAllBytes(imagePath, File.ReadAllBytes(imagePath).Concat(new byte[] { 1 }).ToArray());
        Assert.Throws<InvalidDataException>(() => FileNameVerificationExport.Archive(archive, report, [reviewed]));
        Assert.Equal(existingArchive, File.ReadAllBytes(archive));
        Assert.Equal(originalSource, File.ReadAllBytes(moved));
    }

    private static byte[] Read(ZipArchiveEntry entry)
    {
        using var source = entry.Open();
        using var target = new MemoryStream();
        source.CopyTo(target);
        return target.ToArray();
    }
}
