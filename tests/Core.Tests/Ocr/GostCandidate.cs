using System.Security.Cryptography;
using DocumentTextRecognition.Core.Ocr;
using DocumentTextRecognition.Core.Recognition;

namespace DocumentTextRecognition.Tests.Ocr;

/// <summary>Allows a pinned experimental model to be evaluated with the production OCR rules.</summary>
internal static class GostCandidate
{
    internal const string DirectoryVariable = "DTR_GOST_CANDIDATE_TESSDATA_DIR";
    internal const string ShaVariable = "DTR_GOST_CANDIDATE_SHA256";

    internal static bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DirectoryVariable)) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ShaVariable));

    internal static OcrPair CreatePair(bool thirdOpinion = false)
    {
        OcrComponents.ConfigureRuntime();
        var standard = OcrComponents.FindTessdata() ?? throw new InvalidOperationException("Packaged tessdata is missing.");
        var suppliedPath = Environment.GetEnvironmentVariable(DirectoryVariable);
        var expectedSha = Environment.GetEnvironmentVariable(ShaVariable);
        if (string.IsNullOrWhiteSpace(suppliedPath) || expectedSha is null ||
            expectedSha.Length != 64 || !expectedSha.All(Uri.IsHexDigit))
            throw new InvalidOperationException($"Set {DirectoryVariable} and its locked model checksum in {ShaVariable}.");

        var candidate = Path.GetFullPath(suppliedPath);
        if (OperatingSystem.IsWindows() && !OcrComponents.IsAscii(candidate))
            throw new InvalidOperationException("Use a separate ASCII-only path for the candidate tessdata to keep model evaluation isolated.");
        Verify(candidate, GostTesseractModel.FileName, expectedSha);
        var englishSha = Hash(Path.Combine(standard, "eng.traineddata"));
        Verify(candidate, "eng.traineddata", englishSha);

        OcrPair CreateSpecialist()
        {
            Verify(candidate, GostTesseractModel.FileName, expectedSha);
            Verify(candidate, "eng.traineddata", englishSha);
            var tesseract = new TesseractEngine(candidate, GostTesseractModel.Languages,
                GostTesseractModel.RawDesignation, restrictDesignationAlphabet: false);
            try
            {
                return new(tesseract, new PaddleEngine(OcrComponents.PaddleDir,
                    recognizerName: OcrComponents.PaddleCyrillicRecognizer)) { UseGostFallback = false };
            }
            catch { tesseract.Dispose(); throw; }
        }

        var first = new TesseractEngine(standard);
        try
        {
            return new(first, new PaddleEngine(OcrComponents.PaddleDir), CreateSpecialist)
                { UseThirdOpinion = thirdOpinion };
        }
        catch { first.Dispose(); throw; }
    }

    private static void Verify(string directory, string file, string expected)
    {
        var actual = Hash(Path.Combine(directory, file));
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unexpected SHA-256 for {file}: {actual} (expected {expected}).");
    }

    private static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }
}
