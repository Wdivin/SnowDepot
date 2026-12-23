using System.Text;
using System.Text.RegularExpressions;

namespace SnowDepot;

/// <summary>Пишет лог в файл и передаёт сообщения интерфейсу. Сбой записи лога не мешает работе.</summary>
public sealed partial class LogWriter(ILauncherUi ui)
{
    const string Pattern = "SnowDepot_*.log";
    readonly Lock gate = new();
    bool warned;

    public string? FilePath { get; private set; }

    public void Open(string folder, int retention)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var name = $"SnowDepot_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{Environment.ProcessId}_{Guid.NewGuid().ToString("N")[..8]}.log";
            var path = Path.Combine(folder, name);
            File.WriteAllText(path, "", new UTF8Encoding(true));
            FilePath = path;
            var old = new DirectoryInfo(folder).GetFiles(Pattern)
                .Where(x => x.FullName != path)
                .OrderByDescending(x => x.LastWriteTimeUtc)
                .Skip(retention - 1);
            foreach (var file in old)
            {
                try { file.Delete(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Удалится в следующий раз. */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn($"Не удалось подготовить файл лога: {ex.Message}");
        }
    }

    public void Info(string message) => Write(LogLevel.Info, message);
    public void Ok(string message) => Write(LogLevel.Ok, message);
    public void Warn(string message) => Write(LogLevel.Warn, message);
    public void Detail(string message) => Write(LogLevel.Detail, message);

    public void Write(LogLevel level, string message)
    {
        message = Credentials().Replace(message, "$1***@");
        ui.Report(level, message);
        if (FilePath is null) return;
        try
        {
            lock (gate)
                File.AppendAllText(FilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{Tag(level)}] {message}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (warned) return;
            warned = true;
            ui.Report(LogLevel.Warn, $"Не удалось продолжить запись лога: {ex.Message}");
        }
    }

    public static string Tag(LogLevel level) => level switch
    {
        LogLevel.Command => "CMD",
        _ => level.ToString().ToUpperInvariant(),
    };

    /// <summary>Логин и токен из адреса репозитория не должны попадать в лог.</summary>
    [GeneratedRegex(@"(https?://)[^/@\s]+@", RegexOptions.IgnoreCase)]
    private static partial Regex Credentials();
}
