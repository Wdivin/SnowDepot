using System.Text;
using SnowDepot;

var previousOutput = Console.OutputEncoding;
var previousInput = Console.InputEncoding;
try
{
    Console.OutputEncoding = new UTF8Encoding(false);
    Console.InputEncoding = new UTF8Encoding(false);
    var paths = AppPaths.FromEnvironment();
    var launcher = new Launcher(paths, new ConsoleUi());
    return args switch
    {
        ["play"] => (int)launcher.Play(),
        ["check"] => (int)launcher.Check(),
        ["recover"] => (int)launcher.Recover(),
        ["folders"] => ShowFolders(paths),
        _ => Help(),
    };
}
catch (LauncherException ex)
{
    Console.Error.WriteLine(ex.Message);
    return (int)LauncherResult.Failed;
}
finally
{
    Console.OutputEncoding = previousOutput;
    Console.InputEncoding = previousInput;
}

static int Help()
{
    Console.WriteLine("""
        SnowDepot, консольный режим

          snowdepot-cli check     проверить готовность, ничего не меняя
          snowdepot-cli play      синхронизировать сейвы, запустить игру и сохранить результат
          snowdepot-cli recover   завершить прерванную сессию без запуска игры
          snowdepot-cli folders   показать используемые папки

        Коды возврата: 0 — успешно, 1 — ошибка, 2 — сначала нужно восстановление.
        """);
    return (int)LauncherResult.Failed;
}

static int ShowFolders(AppPaths paths)
{
    // Без файла настроек показываются папки по умолчанию.
    var settings = File.Exists(paths.SettingsFile) ? Settings.Load(paths.SettingsFile) : new Settings();
    var config = LauncherConfig.Resolve(settings, paths);
    Console.WriteLine($"Настройки:           {paths.SettingsFile}");
    Console.WriteLine($"Игра:                {(config.GameExe.Length == 0 ? "не указана" : config.GameExe)}");
    Console.WriteLine($"Рабочая папка игры:  {config.GameWorkingDirectory}");
    Console.WriteLine($"Сейвы игры:          {config.SharedSaves}");
    Console.WriteLine($"Личный репозиторий:  {config.Repository}");
    Console.WriteLine($"Локальные копии:     {config.Backups}");
    Console.WriteLine($"Логи:                {config.Logs}");
    var report = PathGuard.Check(config, paths);
    foreach (var warning in report.Warnings) Console.WriteLine($"Внимание: {warning}");
    foreach (var error in report.Errors) Console.WriteLine($"Ошибка: {error}");
    return report.Errors.Count == 0 ? 0 : 1;
}

sealed class ConsoleUi : ILauncherUi
{
    public void Report(LogLevel level, string message)
    {
        if (level == LogLevel.Detail) return;
        var color = level switch
        {
            LogLevel.Ok => ConsoleColor.Green,
            LogLevel.Warn or LogLevel.Git => ConsoleColor.Yellow,
            LogLevel.Error or LogLevel.Critical => ConsoleColor.Red,
            LogLevel.Command => ConsoleColor.DarkGray,
            _ => ConsoleColor.Cyan,
        };
        Console.ForegroundColor = color;
        Console.WriteLine($"[{LogWriter.Tag(level)}] {message}");
        Console.ResetColor();
    }

    public bool AskPlayOffline(string lastLocalSaveDate)
    {
        Console.WriteLine($"Последние локальные сейвы: {lastLocalSaveDate}.");
        return Ask("Играть офлайн? [Y/N, Enter = N]", ["Y", "N", "Д"], "N") != "N";
    }

    public ConflictChoice AskConflict(SnapshotInfo server, SnapshotInfo offline)
    {
        Console.WriteLine($"  1 - сервер: {server.Date}, {server.Description}");
        Console.WriteLine($"  2 - офлайн: {offline.Date}, {offline.Description}");
        return Ask("Что оставить? [1/2, Enter = 1]", ["1", "2"], "1") == "1" ? ConflictChoice.Server : ConflictChoice.Offline;
    }

    static string Ask(string prompt, string[] allowed, string fallback)
    {
        while (true)
        {
            Console.WriteLine(prompt);
            var answer = Console.ReadLine();
            if (string.IsNullOrWhiteSpace(answer)) return fallback;
            answer = answer.Trim().ToUpperInvariant();
            if (allowed.Contains(answer)) return answer;
            Console.WriteLine($"Не понял ответ '{answer}'.");
        }
    }
}
