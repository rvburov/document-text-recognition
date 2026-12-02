using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DocumentTextRecognition.Core.Recognition;
using DocumentTextRecognition.Dialogs;
using DocumentTextRecognition.Quality;

namespace DocumentTextRecognition.AppTests;

public sealed class FileNameVerificationWindowTests
{
    [Fact]
    public async Task Full_filename_columns_remain_virtualized_and_review_exports_all_rows()
    {
        const int count = 8001;
        var exact = Row("one", "АБВГ.123456.001 Крепёжная планка для силового модуля PACE Спецификация.pdf",
            "АБВГ.123456.001 Крепёжная планка для силового модуля PACE Спецификация.PDF",
            new FieldValues("АБВГ.123456.001", "Крепёжная планка для силового модуля PACE", "Спецификация"));
        var mismatch = Row("two", "Папка/АБВГ.123456.002 Емкость Спецификация.pdf",
            "АБВГ.123456.002 Ёмкость Спецификация.pdf",
            new FieldValues("АБВГ.123456.002", "Ёмкость", "Спецификация"));
        var missing = Row("three", "Проверить.pdf", null, null);
        IReadOnlyList<FileNameVerificationRow> rows = new[] { exact, mismatch, missing }
            .Concat(Enumerable.Range(3, count - 3).Select(i => Row($"file-{i}", $"scan-{i:D5}.pdf", null, null)))
            .ToArray();
        var sample = new FileNameTrainingField("Name", "Ёмкость", new QualityCrop("crops/two/name.png", new string('a', 64)));

        await HeadlessApp.Session.Dispatch(async () =>
        {
            FileNameVerificationRow? inspected = null;
            FileNameVerificationRow? persisted = null;
            IReadOnlyList<FileNameVerificationRow>? exported = null;
            var dialog = new FileNameVerificationDialog(
                (progress, _) =>
                {
                    progress.Report(new(count, count, "Проверка завершена."));
                    return Task.FromResult(rows);
                },
                _ => { },
                (_, row, _) =>
                {
                    inspected = row;
                    return Task.FromResult<IReadOnlyList<FileNameTrainingField>?>([sample]);
                },
                (_, all, _) =>
                {
                    exported = all.ToArray();
                    return Task.FromResult<string?>("Проверка.xlsx");
                },
                (_, _, _) => Task.FromResult<string?>(null),
                row => persisted = row);
            dialog.Show();
            try
            {
                var table = Named<ListBox>(dialog, "Table");
                for (var i = 0; table.ItemCount == 0 && i < 100; i++)
                    await Task.Delay(20);
                Render(dialog);
                Assert.Equal(count, table.ItemCount);
                var headers = Named<Grid>(dialog, "ColumnHeaders").Children.OfType<TextBlock>().Select(t => t.Text);
                Assert.Equal(new[] { "Имя файла", "Результат OCR", "Результат" }, headers);
                var realized = table.GetVisualDescendants().OfType<ListBoxItem>().ToArray();
                Assert.InRange(realized.Length, 1, 80);
                var first = realized.Single(container => ReferenceEquals(container.DataContext, exact));
                var cells = first.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text);
                Assert.Equal(new[] { exact.OriginalName, exact.OcrName, FileNameVerificationRow.Match }, cells);
                Assert.Equal(FileNameVerificationRow.Difference, ((FileNameVerificationRow)table.Items[1]!).Result);
                Assert.Equal(FileNameVerificationRow.NeedsReview, ((FileNameVerificationRow)table.Items[2]!).Result);

                table.SelectedIndex = count - 1;
                table.ScrollIntoView(table.SelectedItem!);
                Render(dialog);
                Assert.Equal($"scan-{count - 1:D5}.pdf", ((FileNameVerificationRow)table.SelectedItem!).OriginalName);
                Assert.InRange(table.GetVisualDescendants().OfType<ListBoxItem>().Count(), 1, 80);

                table.SelectedItem = exact;
                Assert.False(Named<TextBlock>(dialog, "DifferenceText").IsVisible);
                Named<ComboBox>(dialog, "StatusFilter").SelectedIndex = 2;
                var differing = Assert.Single(table.Items.Cast<FileNameVerificationRow>());
                Assert.Same(mismatch, differing);
                table.SelectedItem = mismatch;
                Render(dialog);
                Assert.Equal(3, Named<StackPanel>(dialog, "FieldChecks").Children.Count);
                Assert.Contains("U+0415", Named<TextBlock>(dialog, "DifferenceText").Text);
                Assert.Contains("U+0401", Named<TextBlock>(dialog, "DifferenceText").Text);

                var cropButton = Named<Button>(dialog, "ReviewCrops");
                Assert.True(cropButton.IsEnabled);
                Assert.Equal(0, Named<ComboBox>(dialog, "ReviewCause").SelectedIndex);
                Click(cropButton);
                Assert.Same(mismatch, inspected);
                Assert.Null(persisted);

                Named<ComboBox>(dialog, "ReviewCause").SelectedIndex = 1;
                Assert.Equal(mismatch.OriginalName, Named<TextBox>(dialog, "ConfirmedName").Text);
                Click(Named<Button>(dialog, "SaveReview"));
                Assert.Equal(FileNameReviewCause.Ocr, persisted!.Review!.Cause);
                Assert.Same(sample, Assert.Single(persisted.Review.TrainingFields!));
                Assert.Equal("Ошибка OCR", ((FileNameVerificationRow)table.SelectedItem!).Result);

                Click(Named<Button>(dialog, "ExportExcel"));
                Assert.Equal(count, exported!.Count);
                Assert.Equal(persisted, exported[1]);
                Assert.Equal("Сохранено: Проверка.xlsx", Named<TextBlock>(dialog, "ProgressText").Text);
                return 0;
            }
            finally { dialog.Close(); }
        }, CancellationToken.None);
    }

    private static FileNameVerificationRow Row(string id, string path, string? ocr, FieldValues? values) =>
        new(new QualityAuditRow(id, path, null, null, ocr is null ? "refused" : "proposed",
            ocr, values, ocr is null ? "Не найдено обозначение" : null, null, null, 0, null, []));

    private static T Named<T>(Window window, string name) where T : Control =>
        window.FindControl<T>(name) ?? throw new InvalidOperationException($"Не найден элемент {name}.");

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Render(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
    }
}
