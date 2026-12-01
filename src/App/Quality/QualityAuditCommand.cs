using DocumentTextRecognition.Core.Ocr;

namespace DocumentTextRecognition.Quality;

internal static class QualityAuditCommand
{
    internal static bool Handles(string[] args) => args.Length > 0 && args[0] is "--quality-audit" or "--quality-score";

    internal static int Execute(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += stop;
        try
        {
            if (args[0] == "--quality-score")
            {
                if (args.Length is < 2 or > 3) throw new ArgumentException("Укажите папку отчёта и, при необходимости, путь к заполненной таблице.");
                var folder = Path.GetFullPath(args[1]);
                var workbook = args.Length == 3 ? Path.GetFullPath(args[2]) : Path.Combine(folder, QualityFiles.Workbook);
                var score = QualityReview.ScoreAndArchive(folder, workbook);
                Console.WriteLine($"Сверено {score.Reviewed} из {score.Files}. Точно {score.Correct}, неверно {score.Wrong}, отказов {score.Refused}.");
                if (score.ExactRate is { } accuracy) Console.WriteLine($"Точных имён среди сверенных: {accuracy:P1}.");
                Console.WriteLine($"Примеров для обучения: {score.FeedbackSamples}. Архив: {Path.Combine(folder, QualityFiles.Archive)}");
                return 0;
            }

            var options = ParseAudit(args);
            var run = QualityAuditRunner.Run(options, cancellation.Token, Console.WriteLine);
            if (run.Processed > 0 || run.State == "completed") QualityReview.CreateWorkbook(options.OutputFolder);
            Console.WriteLine($"Прочитано {run.Processed} из {run.Selected}. Отчёт: {options.OutputFolder}");
            if (run.Problem is not null) Console.Error.WriteLine(run.Problem);
            return run.State == "completed" ? 0 : run.State == "stopped" ? 130 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(OcrComponents.Explain(ex));
            return 1;
        }
        finally { Console.CancelKeyPress -= stop; }
    }

    internal static QualityAuditOptions ParseAudit(string[] args)
    {
        if (args.Length < 4)
            throw new ArgumentException("--quality-audit <папка PDF> <папка шаблонов> <новая папка отчёта> [--recursive] [--crops] [--limit N] [--workers N]");
        var recursive = false;
        var crops = false;
        int? limit = null;
        var workers = 0;
        for (var i = 4; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--recursive" when !recursive:
                    recursive = true;
                    break;
                case "--crops" when !crops:
                    crops = true;
                    break;
                case "--limit" when limit is null:
                    limit = ReadPositive(args, ref i, int.MaxValue);
                    break;
                case "--workers" when workers == 0:
                    workers = ReadPositive(args, ref i, 8);
                    break;
                default:
                    throw new ArgumentException($"Неизвестный или повторный ключ «{args[i]}».");
            }
        }
        return new(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.GetFullPath(args[3]), recursive, limit, workers, crops);
    }

    private static int ReadPositive(string[] args, ref int index, int maximum)
    {
        var option = args[index];
        if (++index >= args.Length || !int.TryParse(args[index], out var value) || value < 1 || value > maximum)
            throw new ArgumentException($"Ключ {option} требует целое число от 1 до {maximum}.");
        return value;
    }
}
