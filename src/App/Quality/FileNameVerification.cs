using DocumentTextRecognition.Core.Recognition;
using DocumentTextRecognition.Core.Rename;

namespace DocumentTextRecognition.Quality;

internal enum FileNameReviewCause { Ocr, FileName, Both, Unreadable }

internal sealed record FileNameReview(FileNameReviewCause Cause, string? ConfirmedName,
    IReadOnlyList<FileNameTrainingField>? TrainingFields = null);

internal sealed record FileNameTrainingField(string Role, string Truth, QualityCrop Crop);

internal sealed record FileNameVerificationProgress(int Processed, int? Total = null, string? Message = null);

internal sealed record FileNameFieldCheck(string Label, string? InFileName, string? InOcr, string Result);

internal sealed record FileNameVerificationRow(QualityAuditRow Audit, FileNameReview? Review = null)
{
    internal const string Match = "Совпадает";
    internal const string Difference = "Есть расхождения";
    internal const string NeedsReview = "Требуется проверка";

    private static readonly HashSet<string> TypeKeys = DocTypes.Known.Select(DocTypes.Key).ToHashSet(StringComparer.Ordinal);

    public string OriginalName => Path.GetFileName(Audit.RelativePath);
    public string? OcrName => Audit.Status == "proposed" ? Audit.SuggestedName : null;
    public string AutomaticResult => Compare(Stem(OriginalName), OcrName is { } name ? Stem(name) : null);
    public string Result => Review?.Cause switch
    {
        FileNameReviewCause.Ocr => "Ошибка OCR",
        FileNameReviewCause.FileName => "Ошибка в имени файла",
        FileNameReviewCause.Both => "Ошибки в имени и OCR",
        FileNameReviewCause.Unreadable => "Неразборчиво",
        _ => AutomaticResult,
    };
    public string? Reason => Audit.Reason ?? Audit.Diagnostics.FirstOrDefault(d => d.Stage == "Области" &&
        d.Message.StartsWith("Тип документа отсутствует по настройке шаблона:", StringComparison.Ordinal))?.Message;
    public bool IsMatch => AutomaticResult == Match;

    public IReadOnlyList<FileNameFieldCheck> Fields
    {
        get
        {
            var values = Audit.Status is "proposed" or "refused" ? Audit.Values : null;
            var ocr = values is null
                ? AgreedFields()
                : (values.Designation.Trim(), FilePart(values.Name), FilePart(values.Type).TrimEnd(' ', '.'));
            var original = SplitOriginal(ocr);
            return
            [
                Field("Обозначение", original.Designation, ocr.Item1),
                Field("Наименование", original.Name, ocr.Item2),
                Field("Тип документа", original.Type, ocr.Item3),
            ];
        }
    }

    private (string? Designation, string? Name, string? Type) SplitOriginal(
        (string? Designation, string? Name, string? Type) ocr)
    {
        var stem = Stem(OriginalName);
        // Preserve the literal filename (case, whitespace, and script) for comparisons.
        // The recognizer's canonical designation/type only help find boundaries.
        if (ocr is ({ } designation, { } name, { } type) && stem == $"{designation} {name} {type}")
            return ocr;

        var squeezed = Designations.Squeeze(stem, out var map);
        var match = Designations.FindAll(squeezed).FirstOrDefault(m => m.Index == 0);
        var end = match is null ? 0 : map[match.Length - 1] + 1;
        if (end < stem.Length && !char.IsWhiteSpace(stem[end])) end = 0;
        var originalDesignation = end > 0 ? stem[..end] : null;
        var rest = stem[end..].TrimStart();
        var tail = KnownTypeSuffix(rest);
        if (tail == 0) return (originalDesignation, null, null);
        return (originalDesignation, end > 0 ? rest[..tail].TrimEnd() : null, rest[tail..]);
    }

    private static int KnownTypeSuffix(string text)
    {
        var best = 0;
        var start = text.Length;
        // Keep the longest known suffix, starting at the earliest word.
        for (var words = 0; words < 6 && start > 0; words++)
        {
            while (start > 0 && char.IsWhiteSpace(text[start - 1])) start--;
            while (start > 0 && !char.IsWhiteSpace(text[start - 1])) start--;
            if (start > 0 && TypeKeys.Contains(DocTypes.Key(text[start..]))) best = start;
        }
        return best;
    }

    private (string?, string?, string?) AgreedFields()
    {
        // A rejected one-page read may still have independently confirmed fields.
        // Don't promote a partial read when several pages or template attempts disagree.
        if (Audit.Status != "refused") return default;
        var fields = Audit.Diagnostics.Where(d => d.Role is not null).ToArray();
        if (fields.Select(d => d.Page).Distinct().Count() != 1) return default;

        string? Agreed(string role)
        {
            var candidates = fields.Where(d => d.Role == role).ToArray();
            if (candidates.Length != 1 || candidates[0] is not
                { First: { Problem: null } first, Second: { Problem: null } second }
                || first.Engine == second.Engine || first.ParsedText != second.ParsedText
                || string.IsNullOrWhiteSpace(first.ParsedText)) return null;
            if (role == "Designation" && first.ParsedText.Any(c => char.IsLetter(c) && !TextRules.IsCyrillic(c)))
                return null;
            return FilePart(first.ParsedText);
        }

        return (Agreed("Designation"), Agreed("Name"), Agreed("Type"));
    }

    private static FileNameFieldCheck Field(string label, string? original, string? ocr) =>
        new(label, original, ocr, Compare(original, ocr));

    private static string Compare(string? original, string? ocr) =>
        original is null || string.IsNullOrWhiteSpace(ocr) ? NeedsReview
        : string.Equals(original, ocr, StringComparison.Ordinal) ? Match : Difference;

    private static string Stem(string name) => name.EndsWith(FileNames.Extension, StringComparison.OrdinalIgnoreCase)
        ? name[..^FileNames.Extension.Length] : name;

    private static string FilePart(string text) => text.Replace('"', '\'').Trim();
}
