using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DocumentTextRecognition.Core.Ocr;
using DocumentTextRecognition.Quality;

namespace DocumentTextRecognition.Dialogs;

/// <summary>Shows actual field images; only explicit manual single-line labels become examples.</summary>
internal static class FileNameVerificationEvidenceDialog
{
    internal static async Task<IReadOnlyList<FileNameTrainingField>?> Show(Window owner, string reportFolder,
        FileNameVerificationRow row, CancellationToken ct = default)
    {
        IReadOnlyList<FileNameTrainingField>? result = null;
        var dialog = Ask.Frame("Сверка текста на изображении", 900);
        dialog.SizeToContent = SizeToContent.Manual;
        dialog.Height = 700;
        dialog.MinWidth = 650;
        dialog.MinHeight = 500;
        dialog.CanResize = true;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var status = Text("Получаем вырезки выбранного PDF. Исходный файл не изменяется.");
        var fieldPicker = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
        var zoom = new ComboBox { ItemsSource = new[] { "По ширине", "100 %", "200 %", "300 %" }, SelectedIndex = 0, Width = 135 };
        var image = new Image { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var preview = new ScrollViewer
        {
            Content = image, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Background = new SolidColorBrush(Color.Parse("#F4F6F8")),
        };
        var explanation = Text("");
        var manual = new TextBox { Watermark = "Перепишите видимую строку вручную", AcceptsReturn = false };
        var verified = new CheckBox { Content = "На изображении ровно одна строка; текст сверен посимвольно", IsEnabled = false };
        var selected = Text("Проверенных примеров: 0.");
        var save = new Button { Content = "Сохранить примеры", MinWidth = 150, IsEnabled = false };
        save.Classes.Add("accent");
        var cancel = new Button { Content = "Отмена", MinWidth = 100 };
        var approved = (row.Review?.TrainingFields ?? []).GroupBy(f => f.Role, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        IReadOnlyList<FileNameVerificationCrop> evidence = [];
        FileNameVerificationCrop? current = null;
        Bitmap? bitmap = null;
        var loading = false;
        var closed = false;
        Task? operation = null;

        void Count() => selected.Text = $"Проверенных примеров: {approved.Count}. Только эти изображения и подписи будут сохранены.";
        void ResizeImage()
        {
            if (bitmap is null) return;
            var width = bitmap.PixelSize.Width;
            var scale = zoom.SelectedIndex switch { 1 => 1.0, 2 => 2.0, 3 => 3.0, _ => Math.Min(1.0, 790.0 / width) };
            image.Width = width * scale;
            image.Height = bitmap.PixelSize.Height * scale;
        }
        void Remember()
        {
            if (loading || current is null || !current.CanTeach) return;
            if (verified.IsChecked == true)
            {
                var truth = manual.Text ?? "";
                if (!string.IsNullOrWhiteSpace(truth) && !truth.Any(char.IsControl) && truth.Length <= 4096)
                    approved[current.Role] = new(current.Role, truth.Trim(), current.Crop);
                else verified.IsChecked = false;
            }
            else if (approved.GetValueOrDefault(current.Role)?.Crop == current.Crop)
                approved.Remove(current.Role);
            Count();
        }
        void ShowSelection()
        {
            if (fieldPicker.SelectedIndex < 0 || fieldPicker.SelectedIndex >= evidence.Count) return;
            Remember();
            loading = true;
            try
            {
                current = evidence[fieldPicker.SelectedIndex];
                image.Source = null;
                bitmap?.Dispose();
                var path = QualityFeedbackExport.ResolveCrop(reportFolder, current.Crop);
                using var input = File.OpenRead(path);
                bitmap = new Bitmap(input);
                image.Source = bitmap;
                ResizeImage();
                var prior = approved.GetValueOrDefault(current.Role);
                var same = prior?.Crop == current.Crop;
                manual.Text = same ? prior!.Truth : "";
                manual.IsEnabled = current.CanTeach;
                verified.IsEnabled = current.CanTeach;
                verified.IsChecked = same;
                explanation.Text = current.Problem ?? "Перепишите строку точно: регистр, буквы, цифры и знаки. Не подставляйте предполагаемое слово.";
                status.Text = $"{RoleName(current.Role)} · страница {current.Page}. PDF и шаблоны проверены по SHA-256.";
            }
            catch (Exception ex)
            {
                current = null;
                save.IsEnabled = false;
                status.Text = OcrComponents.Explain(ex);
            }
            finally { loading = false; }
        }

        fieldPicker.SelectionChanged += (_, _) => ShowSelection();
        zoom.SelectionChanged += (_, _) => ResizeImage();
        manual.TextChanged += (_, _) =>
        {
            if (loading) return;
            if (verified.IsChecked == true) verified.IsChecked = false;
            Remember();
        };
        verified.IsCheckedChanged += (_, _) => Remember();
        cancel.Click += (_, _) => dialog.Close();
        save.Click += async (_, _) =>
        {
            Remember();
            save.IsEnabled = false;
            try
            {
                var fields = approved.Values.OrderBy(f => f.Role, StringComparer.Ordinal).ToArray();
                operation = Task.Run(() => FileNameVerificationCrops.ValidateLiveTrainingFields(reportFolder, row.Audit, fields, cancellation.Token));
                await operation;
                if (closed) return;
                result = fields;
                dialog.Close();
            }
            catch (Exception ex) { if (!closed) { status.Text = OcrComponents.Explain(ex); save.IsEnabled = true; } }
        };
        dialog.Opened += (_, _) =>
        {
            operation = Load();
            async Task Load()
            {
                try
                {
                    evidence = await FileNameVerificationCrops.LoadAsync(reportFolder, row.Audit, cancellation.Token);
                    if (closed) return;
                    foreach (var role in approved.Keys.ToArray())
                        if (!evidence.Any(e => e.CanTeach && e.Role == role && e.Crop == approved[role].Crop)) approved.Remove(role);
                    fieldPicker.ItemsSource = evidence.Select(e => $"{RoleName(e.Role)} · страница {e.Page}" + (e.CanTeach ? "" : " · только просмотр")).ToArray();
                    fieldPicker.IsEnabled = evidence.Count > 0;
                    save.IsEnabled = true;
                    Count();
                    if (evidence.Count > 0) fieldPicker.SelectedIndex = 0;
                    else status.Text = "Нет подтверждённых областей для просмотра. Проверьте шаблон или откройте исходный PDF.";
                }
                catch (OperationCanceledException) { if (!closed) status.Text = "Получение изображений остановлено."; }
                catch (Exception ex) { if (!closed) status.Text = OcrComponents.Explain(ex); }
            }
        };
        dialog.Closed += (_, _) =>
        {
            closed = true;
            cancellation.Cancel();
            image.Source = null;
            bitmap?.Dispose();
            bitmap = null;
        };

        var body = new Grid { Margin = new Thickness(20, 16), RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto,Auto,Auto,Auto") };
        var title = Text(row.Audit.RelativePath);
        title.FontWeight = FontWeight.SemiBold;
        body.Children.Add(title);
        var picker = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 10, 0, 10) };
        picker.Children.Add(fieldPicker);
        Grid.SetColumn(zoom, 1); zoom.Margin = new Thickness(8, 0, 0, 0); picker.Children.Add(zoom);
        Add(picker, 1); Add(preview, 2); Add(explanation, 3); Add(manual, 4); Add(verified, 5);
        var info = new StackPanel { Spacing = 5, Margin = new Thickness(0, 8, 0, 0) };
        info.Children.Add(selected); info.Children.Add(status); Add(info, 6); Add(Ask.Buttons(cancel, save), 7);
        dialog.Content = body;
        await dialog.ShowDialog(owner);
        if (operation is not null) await operation;
        return result;

        void Add(Control control, int rowIndex) { Grid.SetRow(control, rowIndex); body.Children.Add(control); }
    }

    private static TextBlock Text(string value) => new() { Text = value, TextWrapping = TextWrapping.Wrap };
    private static string RoleName(string role) => role switch
    {
        "Designation" => "Обозначение", "Name" => "Наименование", "Type" => "Тип документа",
        "Combined" => "Общая область", _ => role,
    };
}
