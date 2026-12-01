using System.Security.Cryptography;
using System.Text.Json;
using DocumentTextRecognition.Core.Recognition;
using DocumentTextRecognition.Quality;

namespace DocumentTextRecognition.AppTests;

public sealed class QualityFeedbackExportTests
{
    [Fact]
    public void Exports_only_confirmed_single_line_crops_from_unchanged_documents()
    {
        var folder = Directory.CreateTempSubdirectory("dtr-feedback-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "crops"));
            var image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jR5kAAAAASUVORK5CYII=");
            File.WriteAllBytes(Path.Combine(folder, "crops", "name.png"), image);
            var crop = new QualityCrop("crops/name.png", Convert.ToHexString(SHA256.HashData(image)));
            var doc = new string('A', 64);
            var otherDoc = new string('B', 64);
            var field = new QualityAuditEvent("OCR", 1, "Наименование", "Name", Crop: crop);
            var fields = new FieldValues("УИЕС.468732.271", "Ёмкость PACE", "Спецификация");
            QualityAuditRow Row(string id, string after, params QualityAuditEvent[] events) =>
                new(id, id + ".pdf", doc, after, "refused", null, null, null, null, null, 1, null, events);
            var rows = new[]
            {
                Row("1", doc, field, field),
                Row("2", doc, field),
                Row("3", otherDoc, field),
                Row("4", doc, field, field with { Page = 2 }),
            };
            File.WriteAllLines(Path.Combine(folder, QualityFiles.Rows), rows.Select(r => JsonSerializer.Serialize(r, QualityFiles.Json)));
            var reviews = rows.ToDictionary(r => r.Id,
                r => new QualityReviewDecision(r.Id, "Эталон.pdf", fields, r.Id != "2"));

            Assert.Equal(1, QualityFeedbackExport.Write(folder, reviews));
            var line = Assert.Single(File.ReadAllLines(Path.Combine(folder, QualityFiles.Feedback)));
            var actual = JsonSerializer.Deserialize<QualityFeedbackSample>(line, QualityFiles.Json);
            Assert.Equal(new QualityFeedbackSample(1, true, doc, "Name", "Ёмкость PACE", true, crop), actual);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
