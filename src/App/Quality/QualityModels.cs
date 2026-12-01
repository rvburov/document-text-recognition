using System.Text.Json;
using System.Text.Json.Serialization;
using DocumentTextRecognition.Core.Imaging;
using DocumentTextRecognition.Core.Recognition;

namespace DocumentTextRecognition.Quality;

internal sealed record QualityAuditOptions(string SourceFolder, string TemplatesFolder, string OutputFolder,
    bool Recursive, int? Limit, int Workers, bool IncludeCrops);

internal sealed record QualityAuditManifest(int SchemaVersion, string RunId, string AppVersion,
    DateTimeOffset StartedUtc, string State, int Found, int Selected, int Processed, int Workers, bool IncludesCrops,
    double ElapsedSeconds, string? Problem = null, IReadOnlyList<string>? TemplateProblems = null,
    string? TesseractVersion = null, IReadOnlyDictionary<string, string>? ModelHashes = null);

internal sealed record QualityAuditRow(string Id, string RelativePath, string? Sha256, string? Sha256After,
    string Status, string? SuggestedName, FieldValues? Values, string? Reason, string? Template, string? Pages,
    double ElapsedMs, RecognitionProvenance? Trace, IReadOnlyList<QualityAuditEvent> Diagnostics,
    IReadOnlyDictionary<string, double>? TimingsMs = null);

internal sealed record QualityAuditEvent(string Stage, int Page, string Message, string? Role = null,
    NormRect? Bounds = null, EngineDiagnostic? First = null, EngineDiagnostic? Second = null,
    QualityCrop? Crop = null);

internal sealed record QualityCrop(string File, string Sha256);

internal sealed record QualityReviewDecision(string Id, string? ExpectedName, FieldValues? ExpectedFields,
    bool VerifiedSingleLineCrops);

internal sealed record QualityScore(int Files, int Reviewed, int Correct, int Wrong, int Refused, int Unreviewed,
    int WithProposal, double? ExactRate, double? Precision, double ProposalRate, int FeedbackSamples);

internal sealed record QualityFeedbackSample(int SchemaVersion, bool Verified, string SourceDocumentSha256,
    string Role, string Truth, bool SingleLine, QualityCrop Crop);

internal static class QualityFiles
{
    internal const string Run = "run.json";
    internal const string Rows = "files.jsonl";
    internal const string Workbook = "Проверка.xlsx";
    internal const string Score = "quality.json";
    internal const string Feedback = "feedback.jsonl";
    internal const string Archive = "Для анализа.zip";
    internal const int SchemaVersion = 1;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static IEnumerable<QualityAuditRow> ReadRows(string folder)
    {
        foreach (var line in File.ReadLines(Path.Combine(folder, Rows)))
            yield return JsonSerializer.Deserialize<QualityAuditRow>(line, Json) ??
                throw new InvalidDataException("В журнале есть пустая запись.");
    }
}
