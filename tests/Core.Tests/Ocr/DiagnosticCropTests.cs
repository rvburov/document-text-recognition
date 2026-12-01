using System.Security.Cryptography;
using System.Text.Json;
using DocumentTextRecognition.Core.Ocr;
using DocumentTextRecognition.Core.Recognition;
using DocumentTextRecognition.Core.Rename;
using DocumentTextRecognition.Core.Templates;
using DocumentTextRecognition.Tests.Samples;
using OpenCvSharp;

namespace DocumentTextRecognition.Tests.Ocr;

[Collection("OCR")]
public sealed class DiagnosticCropTests
{
    [OcrFact]
    public void Omitting_crops_preserves_actual_bundled_pdf_recognition_and_diagnostic_rows()
    {
        var root = Samples();
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "verification.json")));
        var sample = manifest.RootElement.GetProperty("Samples").EnumerateArray()
            .Single(s => s.GetProperty("File").GetString() == "scans/01-specification-a4.pdf");
        var path = Path.Combine(root, sample.GetProperty("File").GetString()!);
        var originalHash = SHA256.HashData(File.ReadAllBytes(path));
        using var template = Assert.IsType<DocTemplate>(TemplateLibrary.Load(
            Path.Combine(root, sample.GetProperty("Template").GetString()!)).Template);

        var withCrops = Read(includeCrops: true);
        var withoutCrops = Read(includeCrops: false);

        Assert.True(withCrops.Result.Values is not null, withCrops.Result.Problem);
        Assert.Equal(sample.GetProperty("ExpectedName").GetString(), FileNames.Build(withCrops.Result.Values!).Name);
        Assert.Equal(withCrops.Result, withoutCrops.Result);
        Assert.Equal(withCrops.Result.Trace, withoutCrops.Result.Trace);
        Assert.True(withCrops.Result.Trace!.TesseractReads > 0);
        Assert.True(withCrops.Result.Trace.PaddleReads > 0);
        Assert.Equal(withCrops.Rows.Count, withoutCrops.Rows.Count);
        Assert.Contains(withCrops.Rows, row => row.Field is not null);
        for (var i = 0; i < withCrops.Rows.Count; i++)
        {
            var expected = withCrops.Rows[i];
            var actual = withoutCrops.Rows[i];
            Assert.Equal(expected with { Field = null }, actual with { Field = null });
            if (expected.Field is not { } field)
            {
                Assert.Null(actual.Field);
                continue;
            }
            var omitted = Assert.IsType<FieldDiagnostic>(actual.Field);
            Assert.Equal(field.Role, omitted.Role);
            Assert.Equal(field.Bounds, omitted.Bounds);
            Assert.Equal(field.First, omitted.First);
            Assert.Equal(field.Second, omitted.Second);
            Assert.Empty(omitted.CropPng);
            Assert.NotEmpty(field.CropPng);
            using var picture = Cv2.ImDecode(field.CropPng, ImreadModes.Grayscale);
            Assert.False(picture.Empty());
            Assert.True(picture.Width > 20 && picture.Height > 20);
        }
        Assert.Equal(originalHash, SHA256.HashData(File.ReadAllBytes(path)));

        (DocumentResult Result, List<RecognitionDiagnostic> Rows) Read(bool includeCrops)
        {
            // Fresh model-choice state keeps this comparison independent of route caching.
            using var pair = OcrPair.CreateReal(OcrComponents.FindTessdata()!);
            var rows = new List<RecognitionDiagnostic>();
            Cv2.SetTheRNG(1729UL);
            var result = includeCrops
                ? DocumentReader.Read(path, [template], pair, CancellationToken.None, rows.Add)
                : DocumentReader.ReadWithDiagnostics(path, [template], pair, CancellationToken.None, rows.Add,
                    includeDiagnosticCrops: false);
            return (result, rows);
        }
    }

    private static string Samples()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "docs", "test-samples");
            if (File.Exists(Path.Combine(path, "verification.json"))) return path;
        }
        throw new DirectoryNotFoundException("Bundled recognition samples were not found above the test assembly.");
    }
}
