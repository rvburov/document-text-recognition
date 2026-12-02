using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DocumentTextRecognition.Common;
using DocumentTextRecognition.Core.Recognition;
using DocumentTextRecognition.Dialogs;
using DocumentTextRecognition.Quality;
using DocumentTextRecognition.Tests.Samples;

namespace DocumentTextRecognition.AppTests;

public sealed class FileNameVerificationTests
{
    private static readonly FieldValues Values = new("УИЕС.468732.271", "Плата Modbus", "Схема электрическая принципиальная");
    private const string Proposal = "УИЕС.468732.271 Плата Modbus Схема электрическая принципиальная.pdf";

    [Fact]
    public void Full_name_and_each_field_check_case_and_alphabet()
    {
        var name = "УИЕC.468732.271 Плата modbus Схема электрическая принципиальная.PDF";
        var row = new FileNameVerificationRow(Audit(Path.Combine("Вложенная", name)));

        Assert.Equal(name, row.OriginalName);
        Assert.Equal(Proposal, row.OcrName);
        Assert.Equal(FileNameVerificationRow.Difference, row.AutomaticResult);
        Assert.Collection(row.Fields,
            field => Assert.Equal(new("Обозначение", "УИЕC.468732.271", Values.Designation, FileNameVerificationRow.Difference), field),
            field => Assert.Equal(new("Наименование", "Плата modbus", Values.Name, FileNameVerificationRow.Difference), field),
            field => Assert.Equal(new("Тип документа", Values.Type, Values.Type, FileNameVerificationRow.Match), field));

        Assert.True(new FileNameVerificationRow(Audit(Path.ChangeExtension(Proposal, ".PDF"))).IsMatch);
    }

    [Fact]
    public void Unknown_boundary_requires_review_while_recognized_fields_remain_visible()
    {
        var row = new FileNameVerificationRow(Audit("УИЕС.468732.271 Плата Modbus Рабочая документация.pdf"));

        Assert.Equal(FileNameVerificationRow.Difference, row.AutomaticResult);
        Assert.Equal(FileNameVerificationRow.Match, row.Fields[0].Result);
        Assert.Null(row.Fields[1].InFileName);
        Assert.Equal(Values.Name, row.Fields[1].InOcr);
        Assert.Equal(FileNameVerificationRow.NeedsReview, row.Fields[2].Result);
    }

    [Fact]
    public void Manual_cause_does_not_change_automatic_result_or_ocr()
    {
        var row = new FileNameVerificationRow(Audit("документ.pdf"), new(FileNameReviewCause.FileName, Proposal));
        Assert.Equal("Ошибка в имени файла", row.Result);
        Assert.Equal(FileNameVerificationRow.Difference, row.AutomaticResult);
        Assert.Equal(Proposal, row.OcrName);
    }

    [Fact]
    public void Refusal_can_display_an_independently_confirmed_field_without_inventing_a_name()
    {
        EngineDiagnostic first = new("Tesseract", Values.Designation, Values.Designation, null);
        EngineDiagnostic second = first with { Engine = "PaddleOCR" };
        var refused = Audit(Proposal) with
        {
            Status = "refused", SuggestedName = null, Values = null,
            Diagnostics = [new("Распознавание", 1, "Обозначение", "Designation", First: first, Second: second)],
        };
        var row = new FileNameVerificationRow(refused);

        Assert.Null(row.OcrName);
        Assert.Equal(FileNameVerificationRow.NeedsReview, row.Result);
        Assert.Equal(FileNameVerificationRow.Match, row.Fields[0].Result);
        Assert.Equal(FileNameVerificationRow.NeedsReview, row.Fields[1].Result);
    }

    [OcrFact]
    public async Task Check_button_covers_separate_and_combined_crop_templates_and_reopens_review()
    {
        using var wb = new Workbench();
        wb.AddTemplate("Раздельные поля", FormKind.Drawing);
        wb.AddTemplate("Общая рамка", FormKind.DrawingA3, Marking.Combined);
        var firstName = "ЮИЛГ.301121.001 Кронштейн Чертеж детали.pdf";
        var otherName = "ПРМД.301261.010 Рама паяная Сборочный чертеж.pdf";
        var first = wb.AddDocument(firstName, FormKind.Drawing, "ЮИЛГ.301121.001", "Кронштейн",
            new ScanOptions { Dpi = 250 }, docType: "Чертеж детали");
        var other = wb.AddDocument(Path.Combine("Подпапка", otherName), FormKind.DrawingA3, "ПРМД.301261.010", "Рама сварная",
            new ScanOptions { Dpi = 250 }, docType: "Сборочный чертеж");
        var before = Directory.GetFiles(wb.Source, "*.pdf", SearchOption.AllDirectories)
            .ToDictionary(path => path, FileHash, StringComparer.Ordinal);
        var data = Path.Combine(Path.GetTempPath(), $"dtr-name-verification-{Guid.NewGuid():N}");
        var previousData = Environment.GetEnvironmentVariable("DTR_DATA_DIR");
        Environment.SetEnvironmentVariable("DTR_DATA_DIR", data);
        try
        {
            new AppSettings
            {
                TemplatesFolder = wb.Templates, SourceFolder = wb.Source, Recursive = true, Workers = 2, CheckUpdates = false,
            }.Save();
            var progress = new Progress<FileNameVerificationProgress>();
            var session = FileNameVerificationSession.Create(wb.Source, wb.Templates, true, 2);
            await HeadlessApp.Session.Dispatch(async () =>
            {
                var window = new MainWindow();
                window.Show();
                try
                {
                    var button = window.Processing.FindControl<Button>("VerifyButton")!;
                    Assert.True(button.IsEnabled);
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var dialog = await WaitFor(() => window.OwnedWindows.OfType<FileNameVerificationDialog>().SingleOrDefault());
                    try
                    {
                        var table = dialog.FindControl<ListBox>("Table")!;
                        var rows = await WaitFor(() => table.IsEnabled && table.ItemCount == 2
                            ? table.Items.Cast<FileNameVerificationRow>().ToArray() : null);
                        var match = Assert.Single(rows, r => r.OriginalName == firstName);
                        var difference = Assert.Single(rows, r => r.OriginalName == otherName);
                        Assert.Equal(FileNameVerificationRow.Match, match.Result);
                        Assert.All(match.Fields, field => Assert.Equal(FileNameVerificationRow.Match, field.Result));
                        Assert.Contains(match.Audit.Diagnostics, item => item.Role == "Designation");
                        Assert.Equal(FileNameVerificationRow.Difference, difference.Result);
                        Assert.Equal("ПРМД.301261.010 Рама сварная Сборочный чертеж.pdf", difference.OcrName);
                        Assert.Equal(FileNameVerificationRow.Difference, difference.Fields[1].Result);
                        Assert.Contains(difference.Audit.Diagnostics, item => item.Role == "Combined");
                        Assert.Equal(first, session.PdfPath(match));
                        Assert.Equal(other, session.PdfPath(difference));

                        table.SelectedItem = difference;
                        dialog.FindControl<ComboBox>("ReviewCause")!.SelectedIndex = 2;
                        dialog.FindControl<Button>("SaveReview")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert.Equal("Ошибка в имени файла", ((FileNameVerificationRow)table.SelectedItem!).Result);
                    }
                    finally { dialog.Close(); }
                }
                finally { window.Close(); }
                return 0;
            }, CancellationToken.None);

            var restored = Assert.IsType<FileNameVerificationSession>(session.FindPrevious());
            var restoredRow = Assert.Single(restored.Run(progress, CancellationToken.None), r => r.OriginalName == otherName);
            Assert.Equal("Ошибка в имени файла", restoredRow.Result);
            Assert.Equal(restoredRow.OcrName, restoredRow.Review!.ConfirmedName);
            Assert.False(Directory.Exists(Path.Combine(restored.Folder, "crops")));

            var after = Directory.GetFiles(wb.Source, "*.pdf", SearchOption.AllDirectories)
                .ToDictionary(path => path, FileHash, StringComparer.Ordinal);
            Assert.Equal(before.OrderBy(pair => pair.Key), after.OrderBy(pair => pair.Key));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DTR_DATA_DIR", previousData);
            if (Directory.Exists(data)) Directory.Delete(data, recursive: true);
        }
    }

    private static string FileHash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static async Task<T> WaitFor<T>(Func<T?> find) where T : class
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            if (find() is { } value) return value;
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Окно не дождалось результатов проверки имён.");
            await Task.Delay(25);
        }
    }

    private static QualityAuditRow Audit(string path) => new("00000001", path, null, null, "proposed", Proposal, Values,
        null, null, null, 0, null, []);
}
