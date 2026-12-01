using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using DocumentTextRecognition.Core.Ocr;
using DocumentTextRecognition.Core.Recognition;
using DocumentTextRecognition.Core.Rename;
using DocumentTextRecognition.Tests.Ocr;
using DocumentTextRecognition.Tests.Samples;
using OpenCvSharp;
using Xunit.Abstractions;

namespace DocumentTextRecognition.Tests.RealDocuments;

/// <summary>
/// One frozen model configuration per test process. The Python controller runs the shipped and
/// candidate configurations separately, then compares all case IDs without dropping refusals.
/// This never changes the packaged model or its hash checks.
/// </summary>
[Collection("OCR")]
public sealed class GostPipelineEvaluationTests(ITestOutputHelper output)
{
    internal const string ConfigVariable = "DTR_GOST_PIPELINE_CONFIG";
    internal const string OutputVariable = "DTR_GOST_PIPELINE_OUTPUT";
    private const string OriginalManifestSha = "3094FB77B835C51CFDED28913BD95AD08A95B168C5C3E6B43E4891359A6D3383";
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    [GostPipelineFact]
    public void Frozen_model_reads_the_complete_real_document_corpus()
    {
        var config = Environment.GetEnvironmentVariable(ConfigVariable)!;
        var outputRoot = Path.GetFullPath(Environment.GetEnvironmentVariable(OutputVariable)
            ?? throw new InvalidOperationException($"{OutputVariable} must be set."));
        Directory.CreateDirectory(outputRoot);
        var originalRoot = RealCorpus.FindTracked() ?? throw new InvalidOperationException("The frozen 49-PDF corpus is missing.");
        Assert.Equal(OriginalManifestSha, Hash(Path.Combine(originalRoot, RealCorpus.ManifestName)));
        var inputs = new List<CorpusInput> { LoadCorpus(originalRoot, "regression-real", 49) };
        var extra = Environment.GetEnvironmentVariable("DTR_GOST_PIPELINE_EXTRA_CORPORA_JSON");
        if (!string.IsNullOrWhiteSpace(extra))
            inputs.AddRange((JsonSerializer.Deserialize<string[]>(extra) ?? []).Select(p => LoadCorpus(p, "undeclared-extra")));
        Assert.Equal(inputs.Count, inputs.Select(i => i.ManifestSha).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(inputs.Count, inputs.Select(i => i.Key).Distinct(StringComparer.Ordinal).Count());

        var preparation = LoadFontPreparation();
        // Every external file is required in this gate. The ordinary regression test's
        // optional-download behavior must not turn a partial run into a complete comparison.
        foreach (var input in inputs)
        foreach (var document in input.Corpus.Documents)
        {
            Assert.NotNull(document.Sha256);
            Assert.True(input.Corpus.Ensure(document) is null, $"Required input missing: {input.Key}/{document.Id}");
        }

        OcrComponents.ConfigureRuntime();
        var inputsRoot = Path.GetFullPath(Environment.GetEnvironmentVariable("DTR_GOST_PIPELINE_INPUTS_DIR")
            ?? throw new InvalidOperationException("DTR_GOST_PIPELINE_INPUTS_DIR must be set."));
        var inputsManifest = Path.Combine(inputsRoot, "frozen-inputs.json");
        if (config == "prepare")
        {
            Directory.CreateDirectory(inputsRoot);
            var frozen = new Dictionary<string, FrozenInput>(StringComparer.Ordinal);
            foreach (var input in inputs)
            foreach (var document in input.Corpus.Documents)
            foreach (var variant in RealVariant.All)
            {
                var key = CaseKey(input.Key, document.Id, variant.Key);
                var path = RealDocumentTests.PrepareDocument(input.Corpus, document, variant,
                    Path.Combine(inputsRoot, input.Key, ShortKey(document.Id), variant.Key));
                frozen.Add(key, new(Path.GetRelativePath(inputsRoot, path), Hash(path), document.Sha256!, input.ManifestSha));
            }
            File.WriteAllText(inputsManifest, JsonSerializer.Serialize(frozen, Json) + "\n");
            output.WriteLine($"Frozen {frozen.Count} full-PDF inputs before any model is evaluated.");
            return;
        }
        var frozenInputs = JsonSerializer.Deserialize<Dictionary<string, FrozenInput>>(File.ReadAllText(inputsManifest), Json)
            ?? throw new InvalidDataException("Frozen input manifest is empty.");
        Assert.Equal(inputs.Sum(i => i.Corpus.Documents.Count) * RealVariant.All.Count, frozenInputs.Count);
        var tessdata = OcrComponents.FindTessdata() ?? throw new InvalidOperationException("Packaged tessdata missing.");
        GostTesseractModel.Validate(tessdata);
        var modelPath = config == "shipped" ? Path.Combine(tessdata, GostTesseractModel.FileName)
            : Path.Combine(Environment.GetEnvironmentVariable(GostCandidate.DirectoryVariable)!, GostTesseractModel.FileName);
        var modelSha = Hash(modelPath);
        var frozenFiles = new[] { modelPath, Path.Combine(tessdata, "rus.traineddata"), Path.Combine(tessdata, "eng.traineddata") }
            .ToDictionary(p => p, Hash, StringComparer.Ordinal);
        using var pair = config == "shipped" ? OcrPair.CreateReal(tessdata)
            : GostCandidate.CreatePair(thirdOpinion: config == "candidate-third-opinion");
        Assert.True(pair.UsePdfText && pair.UseGostFallback && pair.PreferKnownLines);
        Assert.False(pair.BatchFields);
        Assert.Equal(config == "candidate-third-opinion", pair.UseThirdOpinion);
        var rows = new List<PipelineRow>();
        var failures = new List<string>();
        var elapsed = Stopwatch.StartNew();
        foreach (var input in inputs)
        {
            using var temporary = new TempDir("gost-pipeline");
            foreach (var document in input.Corpus.Documents)
            {
                var template = document.Template is null ? document
                    : input.Corpus.Documents.Single(d => d.Id == document.Template);
                var templates = RealDocumentTests.PrepareTemplate(input.Corpus, template,
                    Path.Combine(temporary.Path, "Шаблоны", document.Id));
                var templateBefore = templates.Select(t => (Path: t.FilePath, Sha: Hash(t.FilePath))).ToArray();
                try
                {
                    foreach (var variant in RealVariant.All)
                    {
                        var frozen = frozenInputs[CaseKey(input.Key, document.Id, variant.Key)];
                        Assert.Equal(input.ManifestSha, frozen.ManifestSha256);
                        Assert.Equal(document.Sha256!.ToUpperInvariant(), frozen.SourceSha256.ToUpperInvariant());
                        var frozenPath = Path.Combine(inputsRoot, frozen.Path);
                        Assert.Equal(frozen.Sha256, Hash(frozenPath));
                        var localFolder = Path.Combine(temporary.Path, ShortKey(document.Id), variant.Key);
                        Directory.CreateDirectory(localFolder);
                        var file = Path.Combine(localFolder, "neutral.pdf");
                        File.Copy(frozenPath, file);
                        var before = Hash(file);
                        var diagnostics = new List<RecognitionDiagnostic>();
                        Cv2.SetTheRNG(1729UL);
                        var result = DocumentReader.Read(file, templates, pair, CancellationToken.None, diagnostics.Add);
                        Assert.Equal(before, Hash(file));
                        var expected = new FieldValues(document.Expected.Designation, document.Expected.Name, document.Expected.Type);
                        var readOutcome = result.Values is null ? "Refused"
                            : document.MustRefuse is null && result.Values == expected ? "Exact" : "Wrong";
                        var expectedName = FileNames.Build(expected).Name;
                        var proposed = result.Values is null ? (Name: (string?)null, Problem: result.Problem) : FileNames.Build(result.Values);
                        string? actualName = null;
                        var renameOutcome = "Refused";
                        string? renameProblem = proposed.Problem;
                        if (proposed.Name is { } name)
                        {
                            var renamed = Renamer.Move(file, name, NameTakenPolicy.Skip);
                            actualName = renamed.NewName;
                            renameProblem = renamed.Reason;
                            renameOutcome = renamed.Status == FileStatus.Renamed
                                ? readOutcome == "Exact" && actualName == expectedName ? "Exact" : "Wrong" : "Refused";
                            Assert.NotNull(renamed.FullPath);
                            Assert.Equal(before, Hash(renamed.FullPath!));
                        }
                        if (readOutcome == "Wrong" || renameOutcome == "Wrong") failures.Add($"{input.Key}/{document.Id}/{variant.Key}: wrong accepted value/name");
                        if (result.Trace is null) failures.Add($"{document.Id}/{variant.Key}: missing actual source trace");
                        var baseline = document.Baseline.GetValueOrDefault(variant.Key, RealBaseline.Refused);
                        if (baseline == RealBaseline.Exact && readOutcome != "Exact")
                            failures.Add($"{document.Id}/{variant.Key}: lost a frozen exact document");
                        var crops = RealDocumentTests.SaveCrops(outputRoot, input.Corpus,
                            $"{input.Key}-{document.Id}-{variant.Key}", diagnostics);
                        var pageFonts = input.Partition == "regression-real" ? preparation.GetValueOrDefault(document.Id) : null;
                        if (pageFonts is not null && !pageFonts.SourceSha256.Equals(document.Sha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException($"{document.Id}: font metadata belongs to different source bytes.");
                        rows.Add(new(input.Key, input.Partition, document.Id, variant.Key, document.Producer ?? "unknown",
                            input.FontFamilies.GetValueOrDefault(document.Id, "unclassified"), pageFonts?.Fonts ?? [],
                            document.Sha256!, before, Hash(input.Corpus.PathOf(template)), HashJson(template.Regions),
                            expected, result.Values, expectedName, actualName, readOutcome, renameOutcome,
                            result.Problem, renameProblem, document.MustRefuse, baseline.ToString(), result.Trace,
                            diagnostics.Where(d => d.Field is not null).Select((d, i) => new
                            {
                                d.Stage, d.Field!.Role, d.Field.Bounds, Crop = crops.ElementAtOrDefault(i),
                                d.Field.First, d.Field.Second,
                            }).ToArray()));
                        output.WriteLine($"{config} {input.Key}/{document.Id}/{variant.Key}: read={readOutcome}, rename={renameOutcome}");
                    }
                }
                finally
                {
                    foreach (var (path, sha) in templateBefore) Assert.Equal(sha, Hash(path));
                    foreach (var loaded in templates) loaded.Dispose();
                }
            }
        }
        foreach (var (path, sha) in frozenFiles) Assert.Equal(sha, Hash(path));
        foreach (var input in inputs)
        {
            Assert.Equal(input.ManifestSha, Hash(Path.Combine(input.Corpus.Root, RealCorpus.ManifestName)));
            foreach (var document in input.Corpus.Documents)
                Assert.Equal(document.Sha256!.ToUpperInvariant(), Hash(input.Corpus.PathOf(document)));
        }
        Assert.Equal(inputs.Sum(i => i.Corpus.Documents.Count) * RealVariant.All.Count, rows.Count);
        Assert.Equal(147, rows.Count(r => r.Partition == "regression-real"));
        var resultReport = new
        {
            SchemaVersion = 1, Configuration = config, SelectedModelSha256 = modelSha,
            Environment = new { OS = RuntimeInformation.OSDescription, DotNet = RuntimeInformation.FrameworkDescription, Tesseract = TesseractEngine.Version(), ProcessId = System.Environment.ProcessId },
            Flags = new { pair.UsePdfText, pair.UseGostFallback, pair.PreferKnownLines, pair.BatchFields, pair.UseThirdOpinion },
            CoreAssemblySha256 = Hash(typeof(OcrComponents).Assembly.Location), WallSeconds = elapsed.Elapsed.TotalSeconds,
            Corpora = inputs.Select(i => new { i.Key, i.Partition, i.ManifestSha, Documents = i.Corpus.Documents.Count, Required = true }),
            Missing = Array.Empty<string>(), Counts = Count(rows),
            Groups = new
            {
                ByPartitionAndVariant = Group(rows, r => r.Partition + "|" + r.Variant),
                ByProducerAndVariant = Group(rows, r => r.Producer + "|" + r.Variant),
                ByDeclaredFontAndVariant = Group(rows, r => r.FontFamily + "|" + r.Variant),
                ByEmbeddedPageFontSetAndVariant = Group(rows, r => string.Join(";", r.EmbeddedPageFonts) + "|" + r.Variant),
            },
            Coverage = new
            {
                HeldOutFontDocuments = inputs.Where(i => i.Partition == "held-out-font").Sum(i => i.Corpus.Documents.Count),
                ActualPaperDocuments = inputs.Where(i => i.Partition == "actual-paper").Sum(i => i.Corpus.Documents.Count),
                Note = "Generated raster variants are not actual-paper evidence. Embedded page fonts do not identify a particular title-block field. Additional partitions require their own audited manifests.",
            },
            Failures = failures, Results = rows,
        };
        File.WriteAllText(Path.Combine(outputRoot, "pipeline-report.json"), JsonSerializer.Serialize(resultReport, Json) + "\n");
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    private static CorpusInput LoadCorpus(string directory, string defaultPartition, int? required = null)
    {
        var corpus = RealCorpus.Load(Path.GetFullPath(directory));
        if (required is not null) Assert.Equal(required, corpus.Documents.Count);
        var file = Path.Combine(corpus.Root, RealCorpus.ManifestName);
        using var metadata = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions
            { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = metadata.RootElement;
        var partition = root.TryGetProperty("evaluationPartition", out var p) ? p.GetString()! : defaultPartition;
        var families = root.GetProperty("documents").EnumerateArray().ToDictionary(d => d.GetProperty("id").GetString()!,
            d => d.TryGetProperty("fontFamily", out var f) ? f.GetString() ?? "unclassified" : "unclassified");
        return new(Path.GetFileName(corpus.Root) + "-" + Hash(file)[..8], partition, corpus, Hash(file), families);
    }

    private static Dictionary<string, FontMetadata> LoadFontPreparation()
    {
        var path = Environment.GetEnvironmentVariable("DTR_GOST_PIPELINE_FONT_MANIFEST");
        if (string.IsNullOrWhiteSpace(path)) return [];
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(OriginalManifestSha, json.RootElement.GetProperty("manifestSha256").GetString()!.ToUpperInvariant());
        return json.RootElement.GetProperty("documents").EnumerateArray().ToDictionary(d => d.GetProperty("id").GetString()!,
            d => new FontMetadata(d.GetProperty("sourceSha256").GetString()!,
                d.GetProperty("embeddedPageFonts").EnumerateArray().Select(v => v.GetString()!).ToArray()));
    }

    private static object Count(IEnumerable<PipelineRow> rows)
    {
        var all = rows.ToArray();
        return new { Read = all.Length, Exact = all.Count(r => r.ReadOutcome == "Exact"), Refused = all.Count(r => r.ReadOutcome == "Refused"),
            Wrong = all.Count(r => r.ReadOutcome == "Wrong"), RenamedExactly = all.Count(r => r.RenameOutcome == "Exact"), RenameWrong = all.Count(r => r.RenameOutcome == "Wrong") };
    }
    private static object Group(IEnumerable<PipelineRow> rows, Func<PipelineRow, string> key) =>
        rows.GroupBy(key).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new { Key = g.Key, Counts = Count(g) }).ToArray();
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static string ShortKey(string text) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..12];
    private static string CaseKey(string corpus, string document, string variant) => corpus + "/" + document + "/" + variant;
    private static string HashJson(object? value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));
    private sealed record CorpusInput(string Key, string Partition, RealCorpus Corpus, string ManifestSha, Dictionary<string, string> FontFamilies);
    private sealed record FontMetadata(string SourceSha256, string[] Fonts);
    private sealed record FrozenInput(string Path, string Sha256, string SourceSha256, string ManifestSha256);
    private sealed record PipelineRow(string Corpus, string Partition, string Document, string Variant, string Producer,
        string FontFamily, string[] EmbeddedPageFonts, string SourceSha256, string InputSha256, string TemplateSha256,
        string RegionsSha256, FieldValues Expected, FieldValues? Actual, string? ExpectedFileName, string? ActualFileName,
        string ReadOutcome, string RenameOutcome, string? Problem, string? RenameProblem, string? MustRefuse,
        string Baseline, RecognitionProvenance? Trace, object[] Fields);
}

public sealed class GostPipelineFactAttribute : FactAttribute
{
    public GostPipelineFactAttribute()
    {
        if (!OcrPlatform.Supported) Skip = OcrPlatform.Reason;
        else if (Environment.GetEnvironmentVariable(GostPipelineEvaluationTests.ConfigVariable) is not ("prepare" or "shipped" or "candidate" or "candidate-third-opinion"))
            Skip = "Opt-in frozen-model comparison; run compare_pipelines.py with a pinned candidate.";
    }
}
