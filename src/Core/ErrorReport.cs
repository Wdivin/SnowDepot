using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace SnowDepot;

/// <summary>
/// Текст для сообщения об ошибке. Репозиторий программы публичный, поэтому имена, адреса
/// и пути заменяются, а отправляет текст только сам пользователь.
/// </summary>
public static partial class ErrorReport
{
    public const string IssuesPage = "https://github.com/Wdivin/SnowDepot/issues/new";
    const int LogLines = 80;

    public static string Build(AppPaths paths, string? error, string? logFile)
    {
        var replacements = Replacements(paths);
        var text = new StringBuilder()
            .AppendLine($"SnowDepot {UpdateService.Display(typeof(ErrorReport).Assembly.GetName().Version!)}")
            .AppendLine($"{RuntimeInformation.OSDescription}, {RuntimeInformation.FrameworkDescription}")
            .AppendLine();
        if (!string.IsNullOrWhiteSpace(error)) text.AppendLine("Ошибка:").AppendLine(Clean(error, replacements)).AppendLine();
        try
        {
            if (logFile is not null && File.Exists(logFile))
            {
                text.AppendLine("Журнал:");
                foreach (var line in File.ReadLines(logFile).TakeLast(LogLines)) text.AppendLine(Clean(line, replacements));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { text.AppendLine("Журнал недоступен."); }
        return text.ToString().TrimEnd();
    }

    static string Clean(string text, IReadOnlyList<(Regex Find, string Mark)> replacements)
    {
        text = Address().Replace(text, "<адрес>");
        text = Email().Replace(text, "<почта>");
        foreach (var (find, mark) in replacements) text = find.Replace(text, mark);
        // Всё, что ещё похоже на путь, могло попасть из сообщений Windows или Git.
        return AnyPath().Replace(text, "<путь>");
    }

    static List<(Regex, string)> Replacements(AppPaths paths)
    {
        Settings settings;
        try { settings = Settings.Load(paths.SettingsFile); }
        catch (LauncherException) { settings = new Settings(); }

        // Длинные пути раньше коротких: иначе от вложенной папки осталось бы её имя.
        var folders = new List<(string? Path, string Mark)>
        {
            (settings.Folders.GameExe, "<файл игры>"),
            (settings.Folders.GameWorkingDirectory, "<папка игры>"),
            (settings.Folders.SharedSaves ?? paths.DefaultSharedSaves, "<сейвы игры>"),
            (settings.Folders.Repository ?? paths.DefaultRepository, "<репозиторий>"),
            (settings.Folders.Backups ?? paths.DefaultBackups, "<копии>"),
            (settings.Folders.Logs ?? paths.DefaultLogs, "<логи>"),
            (paths.DataRoot, "<данные SnowDepot>"),
            (paths.LocalAppData, "<AppData>"),
            (paths.PublicRoot, "<PUBLIC>"),
            (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "<профиль>"),
        };
        if (Path.GetDirectoryName(settings.Folders.GameExe) is { Length: > 3 } game) folders.Add((game, "<папка игры>"));
        var result = folders.Where(x => x.Path is { Length: > 3 }).OrderByDescending(x => x.Path!.Length)
            .Select(x => (new Regex(string.Join(@"[\\/]+", x.Path!.TrimEnd('\\', '/').Split('\\', '/').Select(Regex.Escape)), RegexOptions.IgnoreCase), x.Mark))
            .ToList();

        var profiles = ProfileNames.Known(paths).Names.Values.Select(x => (Name: (string?)x, Mark: "<имя профиля>"));
        var names = new (string? Name, string Mark)[]
        {
            (settings.Git.ComputerName, "<компьютер>"), (Environment.MachineName, "<компьютер>"),
            (Environment.UserName, "<пользователь>"), (settings.Git.UserName, "<автор>"), (Environment.UserDomainName, "<домен>"),
        };
        result.AddRange(names.Concat(profiles).Where(x => !string.IsNullOrWhiteSpace(x.Name)).OrderByDescending(x => x.Name!.Length)
            .Select(x => (new Regex($@"(?<!\w){Regex.Escape(x.Name!.Trim())}(?!\w)", RegexOptions.IgnoreCase), x.Mark)));
        return result;
    }

    [GeneratedRegex(@"\b(https?|ssh|git|file)://[^\s'""]+|\b[\w.-]+@[\w.-]+:[^\s'""]+", RegexOptions.IgnoreCase)]
    private static partial Regex Address();

    [GeneratedRegex(@"[\w.+-]+@[\w-]+(\.[\w-]+)+")]
    private static partial Regex Email();

    [GeneratedRegex(@"(?<![\w<])([A-Za-z]:[\\/]|\\\\)[^'""\r\n<>|*?]*")]
    private static partial Regex AnyPath();
}
