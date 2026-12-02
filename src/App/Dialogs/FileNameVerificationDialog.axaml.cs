using System.Collections.ObjectModel;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Threading;
using DocumentTextRecognition.Core.Ocr;
using DocumentTextRecognition.Quality;

namespace DocumentTextRecognition.Dialogs;

internal sealed partial class FileNameVerificationDialog : Window
{
    private static readonly string[] Filters =
        ["Все файлы", "Совпали", "Расхождения", "Нет результата OCR", "Есть решение"];
    private static readonly string[] Causes =
        ["Не указана", "Ошибка OCR", "Ошибка в имени файла", "Ошибки в обоих именах", "Документ нечитаем"];

    private readonly Func<IProgress<FileNameVerificationProgress>, CancellationToken,
        Task<IReadOnlyList<FileNameVerificationRow>>> _run;
    private readonly Action<FileNameVerificationRow> _openPdf;
    private readonly Func<Window, FileNameVerificationRow, CancellationToken,
        Task<IReadOnlyList<FileNameTrainingField>?>>? _crops;
    private readonly Func<Window, IReadOnlyList<FileNameVerificationRow>, CancellationToken, Task<string?>> _exportExcel;
    private readonly Func<Window, IReadOnlyList<FileNameVerificationRow>, CancellationToken, Task<string?>> _exportZip;
    private readonly Action<FileNameVerificationRow>? _reviewChanged;
    private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly CoalescedProgress _progress = new();
    private readonly Dictionary<string, Draft> _drafts = new(StringComparer.Ordinal);
    private Dictionary<string, int> _indices = new(StringComparer.Ordinal);
    private List<FileNameVerificationRow> _rows = [];
    private ObservableCollection<FileNameVerificationRow> _filtered = [];
    private FileNameVerificationRow? _current;
    private FileNameVerificationProgress? _lastProgress;
    private IReadOnlyList<FileNameTrainingField>? _trainingFields;
    private CancellationTokenSource? _work;
    private bool _running;
    private bool _started;
    private bool _closed;
    private bool _loading;
    private bool _changingItems;
    private bool _askingClose;
    private bool _allowClose;

    internal FileNameVerificationDialog(
        Func<IProgress<FileNameVerificationProgress>, CancellationToken,
            Task<IReadOnlyList<FileNameVerificationRow>>> run,
        Action<FileNameVerificationRow> openPdf,
        Func<Window, FileNameVerificationRow, CancellationToken, Task<IReadOnlyList<FileNameTrainingField>?>>? crops,
        Func<Window, IReadOnlyList<FileNameVerificationRow>, CancellationToken, Task<string?>> exportExcel,
        Func<Window, IReadOnlyList<FileNameVerificationRow>, CancellationToken, Task<string?>> exportZip,
        Action<FileNameVerificationRow>? reviewChanged = null)
    {
        _run = run;
        _openPdf = openPdf;
        _crops = crops;
        _exportExcel = exportExcel;
        _exportZip = exportZip;
        _reviewChanged = reviewChanged;
        InitializeComponent();

        StatusFilter.ItemsSource = Filters;
        StatusFilter.SelectedIndex = 0;
        ReviewCause.ItemsSource = Causes;
        Table.ItemsSource = _filtered;
        ReviewCrops.IsVisible = crops is not null;
        SearchBox.TextChanged += (_, _) => ApplyFilter();
        StatusFilter.SelectionChanged += (_, _) => ApplyFilter();
        Table.SelectionChanged += (_, _) =>
        {
            if (!_changingItems) ShowRow(Table.SelectedItem as FileNameVerificationRow);
        };
        ReviewCause.SelectionChanged += (_, _) => ChangeCause();
        ConfirmedName.TextChanged += (_, _) => RememberDraft();
        SaveReview.Click += (_, _) => Save();
        OpenPdf.Click += (_, _) => OpenSelectedPdf();
        ReviewCrops.Click += async (_, _) => await ReviewSelectedCrops();
        ExportExcel.Click += async (_, _) => await Export(_exportExcel, "Сохранение Excel…");
        ExportZip.Click += async (_, _) => await Export(_exportZip, "Подготовка архива…");
        CancelRun.Click += (_, _) => Stop();
        CloseDialog.Click += (_, _) => Close();
        SizeChanged += (_, _) => ArrangeDetails();
        Opened += async (_, _) => await Run();
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            _closed = true;
            _progressTimer.Stop();
            _work?.Cancel();
        };
        _progressTimer.Tick += (_, _) => PumpProgress();
        UpdateControls();
        UpdateCounts();
    }

    private async Task Run()
    {
        if (_started) return;
        _started = true;
        _running = true;
        using var cancellation = new CancellationTokenSource();
        _work = cancellation;
        UpdateControls();
        _progressTimer.Start();
        try
        {
            var rows = await _run(_progress, cancellation.Token);
            if (_closed) return;
            PumpProgress();
            _indices = rows.Select((row, index) => (row.Audit.Id, Index: index))
                .ToDictionary(item => item.Id, item => item.Index, StringComparer.Ordinal);
            _rows = rows.ToList();
            ApplyFilter();
            ProgressText.Text = cancellation.IsCancellationRequested
                ? $"Проверка остановлена. Получено результатов: {_rows.Count}."
                : _lastProgress?.Message ?? $"Проверено файлов: {_rows.Count}.";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_closed) ProgressText.Text = "Проверка остановлена.";
        }
        catch (Exception exception)
        {
            if (!_closed) ProgressText.Text = "Не удалось выполнить проверку. " + OcrComponents.Explain(exception);
        }
        finally
        {
            _progressTimer.Stop();
            _work = null;
            _running = false;
            if (!_closed)
            {
                UpdateControls();
                UpdateCounts();
            }
        }
    }

    private void PumpProgress()
    {
        if (_progress.Take() is not { } update) return;
        _lastProgress = update;
        if (_work?.IsCancellationRequested == true || _closed) return;
        ProgressBar.IsIndeterminate = update.Total is not > 0;
        if (update.Total is { } total && total > 0)
        {
            ProgressBar.Maximum = total;
            ProgressBar.Value = Math.Clamp(update.Processed, 0, total);
        }
        ProgressText.Text = update.Message ??
            (update.Total is { } count ? $"Проверено {update.Processed} из {count}." : $"Проверено файлов: {update.Processed}.");
    }

    private void Stop()
    {
        if (_work is null || _work.IsCancellationRequested) return;
        ProgressText.Text = _running ? "Проверка останавливается…" : "Действие отменяется…";
        _work.Cancel();
        UpdateControls();
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_work is not null)
        {
            e.Cancel = true;
            Stop();
            return;
        }
        if (_allowClose || _drafts.Count == 0) return;
        e.Cancel = true;
        if (_askingClose) return;
        _askingClose = true;
        try
        {
            if (await Ask.Show(this, "Несохранённые решения",
                "В некоторых строках есть несохранённые изменения. Закрыть окно?", "Вернуться", "Закрыть окно"))
            {
                _allowClose = true;
                Close();
            }
        }
        finally { _askingClose = false; }
    }

    private bool IsVisibleRow(FileNameVerificationRow row)
    {
        var filter = StatusFilter.SelectedIndex switch
        {
            1 => row.IsMatch,
            2 => !row.IsMatch && !string.IsNullOrEmpty(row.OcrName),
            3 => string.IsNullOrEmpty(row.OcrName),
            4 => row.Review is not null,
            _ => true,
        };
        var search = SearchBox.Text?.Trim();
        return filter && (string.IsNullOrEmpty(search) ||
            row.OriginalName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            row.OcrName?.Contains(search, StringComparison.OrdinalIgnoreCase) == true);
    }

    private void ApplyFilter()
    {
        var selectedId = _current?.Audit.Id;
        _changingItems = true;
        try
        {
            _filtered = new ObservableCollection<FileNameVerificationRow>(_rows.Where(IsVisibleRow));
            Table.ItemsSource = _filtered;
            Table.SelectedItem = selectedId is null ? null : _filtered.FirstOrDefault(row => row.Audit.Id == selectedId);
        }
        finally { _changingItems = false; }
        ShowRow(Table.SelectedItem as FileNameVerificationRow);
        UpdateCounts();
    }

    private void UpdateCounts()
    {
        CountText.Text = _rows.Count == _filtered.Count
            ? $"Файлов: {_rows.Count}"
            : $"Показано {_filtered.Count} из {_rows.Count}";
        EmptyText.IsVisible = _filtered.Count == 0;
        EmptyText.Text = _running ? "Результаты появятся после проверки."
            : _rows.Count == 0 ? "Результатов проверки нет." : "Нет файлов по выбранному фильтру.";
    }

    private void ShowRow(FileNameVerificationRow? row)
    {
        _current = row;
        Details.IsVisible = row is not null;
        ArrangeDetails();
        if (row is null)
        {
            _trainingFields = null;
            UpdateControls();
            return;
        }

        SelectedPath.Text = row.Audit.RelativePath;
        SelectedPath.IsVisible = !string.Equals(row.Audit.RelativePath, row.OriginalName, StringComparison.Ordinal);
        WriteDifferences(row.OriginalName, row.OcrName, row.IsMatch);
        OcrReason.Text = row.Reason;
        OcrReason.IsVisible = !string.IsNullOrWhiteSpace(row.Reason);
        FieldChecks.Children.Clear();
        foreach (var field in row.Fields)
        {
            FieldChecks.Children.Add(new Border
            {
                Classes = { "kv" },
                Child = new StackPanel
                {
                    Spacing = 3,
                    Children =
                    {
                        new TextBlock { Text = field.Label, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                        new SelectableTextBlock { Text = $"Имя: {field.InFileName ?? "—"}", TextWrapping = TextWrapping.Wrap },
                        new SelectableTextBlock { Text = $"OCR: {field.InOcr ?? "—"}", TextWrapping = TextWrapping.Wrap },
                        new TextBlock { Text = field.Result, Classes = { "hint" }, TextWrapping = TextWrapping.Wrap },
                    },
                },
            });
        }

        var draft = _drafts.GetValueOrDefault(row.Audit.Id) ?? new Draft(CauseIndex(row.Review?.Cause),
            row.Review?.ConfirmedName ?? "", row.Review?.TrainingFields);
        _loading = true;
        try
        {
            ReviewCause.SelectedIndex = draft.CauseIndex;
            ConfirmedName.Text = draft.Name;
            _trainingFields = draft.TrainingFields;
        }
        finally { _loading = false; }
        Message(null);
        UpdateControls();
    }

    private void ArrangeDetails()
    {
        var hasRow = _current is not null;
        var side = hasRow && Bounds.Width >= 940;
        Body.ColumnDefinitions[1].Width = new GridLength(side ? 335 : 0);
        Body.RowDefinitions[1].Height = new GridLength(hasRow && !side ? 230 : 0);
        Grid.SetColumn(Details, side ? 1 : 0);
        Grid.SetRow(Details, side ? 0 : 1);
        Details.Margin = side ? new Thickness(10, 0, 0, 0) : new Thickness(0, 8, 0, 0);
    }

    private void WriteDifferences(string original, string? ocr, bool matches)
    {
        var left = original.EnumerateRunes().ToArray();
        var right = (ocr ?? "—").EnumerateRunes().ToArray();
        var start = 0;
        while (start < left.Length && start < right.Length && left[start] == right[start]) start++;
        var end = 0;
        while (end < left.Length - start && end < right.Length - start &&
            left[^(end + 1)] == right[^(end + 1)]) end++;
        var mismatch = !matches && ocr is not null && (start < left.Length || start < right.Length);
        var highlight = this.FindResource("Brush.Highlight") as IBrush ?? Brushes.LightGoldenrodYellow;
        Draw(OriginalDetail, left);
        Draw(OcrDetail, right);
        var leftLength = left.Length - start - end;
        var rightLength = right.Length - start - end;
        DifferenceText.IsVisible = mismatch;
        DifferenceText.Text = !mismatch ? null
            : leftLength <= 8 && rightLength <= 8
                ? $"Различие с позиции {start + 1}: {Codes(left, leftLength)} → {Codes(right, rightLength)}."
                : $"Различие с позиции {start + 1}.";

        void Draw(SelectableTextBlock block, Rune[] text)
        {
            var spans = new InlineCollection();
            if (mismatch)
            {
                spans.Add(new Run(Slice(text, 0, start)));
                spans.Add(new Run(Slice(text, start, text.Length - start - end)) { Background = highlight });
                spans.Add(new Run(Slice(text, text.Length - end, end)));
            }
            else spans.Add(new Run(Slice(text, 0, text.Length)));
            block.Inlines = spans;
        }

        static string Slice(Rune[] text, int offset, int size) =>
            string.Concat(text.AsSpan(offset, size).ToArray().Select(rune => rune.ToString()));
        string Codes(Rune[] text, int size) =>
            size == 0 ? "пусто" : string.Join(" ", text.AsSpan(start, size).ToArray().Select(rune => $"U+{rune.Value:X4}"));
    }

    private static int CauseIndex(FileNameReviewCause? cause) => cause switch
    {
        FileNameReviewCause.Ocr => 1,
        FileNameReviewCause.FileName => 2,
        FileNameReviewCause.Both => 3,
        FileNameReviewCause.Unreadable => 4,
        _ => 0,
    };

    private void ChangeCause()
    {
        if (_loading || _current is null) return;
        _loading = true;
        try
        {
            ConfirmedName.Text = ReviewCause.SelectedIndex switch
            {
                1 => _current.OriginalName,
                2 => _current.OcrName,
                3 => _current.Review?.Cause == FileNameReviewCause.Both ? _current.Review.ConfirmedName : "",
                _ => "",
            };
            if (ReviewCause.SelectedIndex is 0 or 4) _trainingFields = null;
        }
        finally { _loading = false; }
        RememberDraft();
        if (ReviewCause.SelectedIndex == 2 && string.IsNullOrWhiteSpace(_current.OcrName))
            Message("Результата OCR нет. Для своего имени выберите «Ошибки в обоих именах».");
    }

    private void RememberDraft()
    {
        if (_loading || _current is null) return;
        var draft = new Draft(ReviewCause.SelectedIndex, ConfirmedName.Text ?? "", _trainingFields);
        var saved = new Draft(CauseIndex(_current.Review?.Cause), _current.Review?.ConfirmedName ?? "",
            _current.Review?.TrainingFields);
        if (draft == saved) _drafts.Remove(_current.Audit.Id);
        else _drafts[_current.Audit.Id] = draft;
        Message(null);
        UpdateControls();
    }

    private bool TryReview(out FileNameReview? review)
    {
        review = null;
        var index = ReviewCause.SelectedIndex;
        if (index <= 0)
        {
            if (_trainingFields is not { Count: > 0 }) return true;
            Message("Выберите причину ошибки, чтобы сохранить подтверждённые вырезки.");
            return false;
        }
        if (index == 4)
        {
            review = new(FileNameReviewCause.Unreadable, null);
            return true;
        }
        var name = ConfirmedName.Text?.Trim() ?? "";
        if (name.Length == 0 || name.Any(char.IsControl) || name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
            name is "." or ".." || name.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            Message("Введите полное имя PDF без пути.");
            return false;
        }
        if (!name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) name += ".pdf";
        var cause = index == 1 ? FileNameReviewCause.Ocr : index == 2 ? FileNameReviewCause.FileName : FileNameReviewCause.Both;
        review = new(cause, name, _trainingFields);
        return true;
    }

    private void Save()
    {
        if (_work is not null || _current is not { } current || !TryReview(out var review)) return;
        var updated = current with { Review = review };
        try { _reviewChanged?.Invoke(updated); }
        catch (Exception exception)
        {
            Message("Не удалось сохранить решение. " + OcrComponents.Explain(exception));
            return;
        }

        _rows[_indices[current.Audit.Id]] = updated;
        _drafts.Remove(current.Audit.Id);
        var selected = Table.SelectedIndex;
        _changingItems = true;
        try
        {
            if (IsVisibleRow(updated))
            {
                _filtered[selected] = updated;
                Table.SelectedIndex = selected;
            }
            else
            {
                _filtered.RemoveAt(selected);
                Table.SelectedIndex = Math.Min(selected, _filtered.Count - 1);
            }
        }
        finally { _changingItems = false; }
        ShowRow(Table.SelectedItem as FileNameVerificationRow);
        if (_current?.Audit.Id == updated.Audit.Id) Message("Решение сохранено.");
        UpdateCounts();
    }

    private void OpenSelectedPdf()
    {
        if (_current is not { } row || _work is not null) return;
        try { _openPdf(row); }
        catch (Exception exception) { Message("Не удалось открыть PDF. " + OcrComponents.Explain(exception)); }
    }

    private async Task ReviewSelectedCrops()
    {
        if (_crops is null || _current is not { } current || _work is not null) return;
        // A crop review can precede an attribution. This temporary row only supplies draft text to the editor.
        var evidenceRow = _trainingFields is null ? current : current with
        {
            Review = (current.Review ?? new FileNameReview(FileNameReviewCause.Unreadable, null)) with
                { TrainingFields = _trainingFields },
        };
        using var cancellation = new CancellationTokenSource();
        _work = cancellation;
        Message("Подготовка вырезок…");
        UpdateControls();
        try
        {
            var fields = await _crops(this, evidenceRow, cancellation.Token);
            if (_closed) return;
            if (!cancellation.IsCancellationRequested && fields is not null)
            {
                _trainingFields = fields.Count == 0 ? null : fields;
                RememberDraft();
                if (_trainingFields is not null)
                    Message(ReviewCause.SelectedIndex is >= 1 and <= 3
                        ? "Сохраните решение, чтобы включить метки в архив."
                        : "Выберите причину ошибки и сохраните решение, чтобы включить метки в архив.");
            }
            else Message(null);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_closed) Message(null);
        }
        catch (Exception exception)
        {
            if (!_closed) Message("Не удалось подготовить вырезки. " + OcrComponents.Explain(exception));
        }
        finally
        {
            _work = null;
            if (!_closed) UpdateControls();
        }
    }

    private async Task Export(Func<Window, IReadOnlyList<FileNameVerificationRow>, CancellationToken, Task<string?>> export,
        string working)
    {
        if (_work is not null || _rows.Count == 0) return;
        using var cancellation = new CancellationTokenSource();
        _work = cancellation;
        var previous = ProgressText.Text;
        ProgressText.Text = working;
        UpdateControls();
        try
        {
            var saved = await export(this, _rows, cancellation.Token);
            if (!_closed) ProgressText.Text = saved is null ? previous : "Сохранено: " + saved;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_closed) ProgressText.Text = previous;
        }
        catch (Exception exception)
        {
            if (!_closed) ProgressText.Text = "Не удалось сохранить файл. " + OcrComponents.Explain(exception);
        }
        finally
        {
            _work = null;
            if (!_closed) UpdateControls();
        }
    }

    private void UpdateControls()
    {
        var busy = _work is not null;
        var editing = !busy && _current is not null;
        var hasRows = !busy && _rows.Count > 0;
        SearchBox.IsEnabled = StatusFilter.IsEnabled = Table.IsEnabled = hasRows;
        ExportExcel.IsEnabled = ExportZip.IsEnabled = hasRows;
        ProgressBar.IsVisible = _running || busy;
        if (!_running) ProgressBar.IsIndeterminate = true;
        CancelRun.IsVisible = _running;
        CancelRun.IsEnabled = _running && _work?.IsCancellationRequested == false;
        OpenPdf.IsEnabled = ReviewCause.IsEnabled = SaveReview.IsEnabled = editing;
        NameEditor.IsVisible = ReviewCause.SelectedIndex is >= 1 and <= 3;
        ConfirmedName.IsReadOnly = ReviewCause.SelectedIndex != 3;
        ConfirmedName.IsEnabled = editing;
        ReviewCrops.IsEnabled = editing && _crops is not null;
        var count = _trainingFields?.Count ?? 0;
        TrainingCount.IsVisible = count > 0;
        TrainingCount.Text = $"Подтверждено вырезок: {count}";
    }

    private void Message(string? message)
    {
        ReviewMessage.Text = message;
        ReviewMessage.IsVisible = !string.IsNullOrEmpty(message);
    }

    private sealed record Draft(int CauseIndex, string Name, IReadOnlyList<FileNameTrainingField>? TrainingFields);

    private sealed class CoalescedProgress : IProgress<FileNameVerificationProgress>
    {
        private FileNameVerificationProgress? _latest;

        public void Report(FileNameVerificationProgress value) => Interlocked.Exchange(ref _latest, value);

        public FileNameVerificationProgress? Take() => Interlocked.Exchange(ref _latest, null);
    }
}
