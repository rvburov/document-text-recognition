using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DocumentTextRecognition.Common;
using DocumentTextRecognition.Dialogs;
using DocumentTextRecognition.Quality;

namespace DocumentTextRecognition.Pages;

public partial class ProcessingPage
{
    private bool _verificationOpen;

    private async void OnVerify(object? sender, RoutedEventArgs e)
    {
        if (IsRunning || _verificationOpen) return;
        var settings = _main.Settings;
        if (!Directory.Exists(settings.TemplatesFolder))
        {
            ShowNotice("danger", "OctagonAlert", "Папка шаблонов не найдена.", "Выбрать другую…", "templates");
            return;
        }
        if (!Directory.Exists(settings.SourceFolder))
        {
            ShowNotice("danger", "OctagonAlert", "Папка с PDF не найдена.", "Выбрать другую…", "source");
            return;
        }

        _verificationOpen = true;
        RunButton.IsEnabled = VerifyButton.IsEnabled = false;
        try
        {
            var fresh = FileNameVerificationSession.Create(settings.SourceFolder, settings.TemplatesFolder,
                settings.Recursive, settings.Workers);
            var session = fresh;
            if (await Task.Run(fresh.FindPrevious) is { Previous: { } saved } previous &&
                !await Ask.Show(_main, "Проверить имена PDF",
                    $"Есть проверка от {saved.StartedUtc.ToLocalTime():dd.MM.yyyy HH:mm}. Открыть её с сохранёнными отметками или перечитать PDF?",
                    "Открыть сохранённую", "Новая проверка"))
                session = previous;

            var dialog = new FileNameVerificationDialog(
                (progress, ct) => Task.Run(() => session.Run(progress, ct)),
                row =>
                {
                    var path = session.PdfPath(row);
                    if (!File.Exists(path)) throw new FileNotFoundException("Файл не найден. Возможно, его переместили или переименовали.", path);
                    WindowsShell.Open(path);
                },
                (owner, row, ct) => FileNameVerificationEvidenceDialog.Show(owner, session.Folder, row, ct),
                (owner, rows, ct) => ExportVerification(owner, rows, session.Folder, archive: false, ct),
                (owner, rows, ct) => ExportVerification(owner, rows, session.Folder, archive: true, ct),
                session.SaveReview);
            await dialog.ShowDialog(_main);
        }
        catch (Exception ex)
        {
            AppLog.Error("Не удалось открыть проверку имён", ex);
            await Ask.Info(_main, "Проверка имён PDF", ex.Message);
        }
        finally
        {
            _verificationOpen = false;
            UpdateHints();
        }
    }

    private static async Task<string?> ExportVerification(Window owner, IReadOnlyList<FileNameVerificationRow> rows,
        string reportFolder, bool archive, CancellationToken ct)
    {
        var extension = archive ? "zip" : "xlsx";
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = archive ? "Сохранить архив для анализа" : "Сохранить проверку имён",
            SuggestedFileName = (archive ? "Для анализа" : "Проверка имён") + $".{extension}",
            DefaultExtension = extension,
            FileTypeChoices = [new FilePickerFileType(extension.ToUpperInvariant()) { Patterns = [$"*.{extension}"] }],
        });
        if (file?.TryGetLocalPath() is not { } path) return null;
        if (!string.Equals(Path.GetExtension(path), "." + extension, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"Выберите имя с расширением .{extension}.");

        return await Task.Run(() =>
        {
            if (archive)
            {
                var samples = FileNameVerificationExport.Archive(path, reportFolder, rows);
                return $"{path}. Подтверждённых вырезок: {samples}.";
            }
            FileNameVerificationExport.Workbook(path, rows);
            return path;
        }, ct);
    }
}
