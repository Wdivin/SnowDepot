using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SnowDepot;

/// <summary>Файл settings.json. Пустой путь означает папку по умолчанию.</summary>
public sealed class Settings
{
    public const int CurrentSchema = 1;

    public int SchemaVersion { get; set; } = CurrentSchema;
    public FolderSettings Folders { get; set; } = new();
    public GameSettings Game { get; set; } = new();
    public GitSettings Git { get; set; } = new();
    public HistorySettings History { get; set; } = new();
    public LogSettings Logs { get; set; } = new();

    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static Settings Load(string path)
    {
        if (!File.Exists(path))
            throw new LauncherException($"Не найден файл настроек: {path}");
        Settings? settings;
        try
        {
            settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Json);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new LauncherException($"Не удалось прочитать настройки '{path}': {ex.Message}", ex);
        }
        if (settings is null || settings.Folders is null || settings.Game is null || settings.Git is null ||
            settings.History is null || settings.Logs is null)
            throw new LauncherException($"В настройках '{path}' пропущен обязательный раздел.");
        if (settings.SchemaVersion is < 1 or > CurrentSchema)
            throw new LauncherException($"Настройки '{path}' созданы другой версией приложения (схема {settings.SchemaVersion}).");
        return settings;
    }

    public void Save(string path) => AtomicFile.Write(path, JsonSerializer.Serialize(this, Json));
}

public sealed class FolderSettings
{
    public string? GameExe { get; set; }
    public string? GameWorkingDirectory { get; set; }
    public string? SharedSaves { get; set; }
    public string? Repository { get; set; }
    public string? Backups { get; set; }
    public string? Logs { get; set; }
}

public sealed class GameSettings
{
    public string? Arguments { get; set; }
}

public sealed class GitSettings
{
    public string Remote { get; set; } = "origin";
    public string Branch { get; set; } = "main";
    public string? UserName { get; set; }
    public string? UserEmail { get; set; }
    public string CommitMessage { get; set; } = "Auto-save";

    /// <summary>Как подписывать этот компьютер в истории. Пусто — имя Windows.</summary>
    public string? ComputerName { get; set; }

    /// <summary>Сколько секунд ждать, если сетевая команда Git ничего не передаёт.</summary>
    public int NetworkTimeoutSeconds { get; set; } = 60;
}

public sealed class HistorySettings
{
    public bool Compact { get; set; } = true;
    public int MinSnapshots { get; set; } = 2;
    public int MaxSnapshots { get; set; } = 10;
}

public sealed class LogSettings
{
    public int Retention { get; set; } = 20;
}

/// <summary>Проверенные настройки с подставленными папками по умолчанию.</summary>
public sealed partial record LauncherConfig
{
    public required string GameExe { get; init; }
    public required string GameWorkingDirectory { get; init; }
    public required string GameArguments { get; init; }
    public required string SharedSaves { get; init; }
    public required string Repository { get; init; }
    public required string Backups { get; init; }
    public required string Logs { get; init; }
    public required string Remote { get; init; }
    public required string Branch { get; init; }
    public required string? UserName { get; init; }
    public required string? UserEmail { get; init; }
    public required string CommitMessage { get; init; }
    public required string ComputerName { get; init; }
    public required TimeSpan NetworkTimeout { get; init; }
    public required bool Compact { get; init; }
    public required int MinSnapshots { get; init; }
    public required int MaxSnapshots { get; init; }
    public required int LogRetention { get; init; }

    public string GameProcessName =>
        GameExe.Length == 0 ? "SnowRunner" : Path.GetFileNameWithoutExtension(GameExe);

    public static LauncherConfig Resolve(Settings settings, AppPaths paths)
    {
        var history = settings.History;
        InRange(history.MinSnapshots, 1, int.MaxValue, "MinSnapshots");
        InRange(history.MaxSnapshots, 1, int.MaxValue, "MaxSnapshots");
        if (history.MaxSnapshots <= history.MinSnapshots)
            throw new LauncherException("MaxSnapshots должен быть больше MinSnapshots.");
        InRange(settings.Logs.Retention, 1, 1000, "Logs.Retention");
        InRange(settings.Git.NetworkTimeoutSeconds, 10, 600, "NetworkTimeoutSeconds");

        var remote = NotEmpty(settings.Git.Remote, "Git.Remote");
        if (!RemoteName().IsMatch(remote))
            throw new LauncherException($"Недопустимое имя remote: '{remote}'.");

        var exe = Folder(settings.Folders.GameExe, "", "GameExe");
        return new LauncherConfig
        {
            GameExe = exe,
            GameWorkingDirectory = Folder(settings.Folders.GameWorkingDirectory,
                exe.Length == 0 ? "" : Path.GetDirectoryName(exe) ?? "", "GameWorkingDirectory"),
            GameArguments = settings.Game.Arguments?.Trim() ?? "",
            SharedSaves = Folder(settings.Folders.SharedSaves, paths.DefaultSharedSaves, "SharedSaves"),
            Repository = Folder(settings.Folders.Repository, paths.DefaultRepository, "Repository"),
            Backups = Folder(settings.Folders.Backups, paths.DefaultBackups, "Backups"),
            Logs = Folder(settings.Folders.Logs, paths.DefaultLogs, "Logs"),
            Remote = remote,
            Branch = NotEmpty(settings.Git.Branch, "Git.Branch"),
            UserName = Trimmed(settings.Git.UserName),
            UserEmail = Trimmed(settings.Git.UserEmail),
            CommitMessage = NotEmpty(settings.Git.CommitMessage, "Git.CommitMessage"),
            ComputerName = Trimmed(settings.Git.ComputerName) ?? Environment.MachineName,
            NetworkTimeout = TimeSpan.FromSeconds(settings.Git.NetworkTimeoutSeconds),
            Compact = history.Compact,
            MinSnapshots = history.MinSnapshots,
            MaxSnapshots = history.MaxSnapshots,
            LogRetention = settings.Logs.Retention,
        };
    }

    static string Folder(string? value, string fallback, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        var expanded = Environment.ExpandEnvironmentVariables(value.Trim());
        if (!Path.IsPathFullyQualified(expanded))
            throw new LauncherException($"Укажи полный путь для {name}: '{value}'.");
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new LauncherException($"Недопустимый путь для {name}: '{value}'.", ex);
        }
    }

    static string NotEmpty(string? value, string name) => Trimmed(value)
        ?? throw new LauncherException($"{name} не должен быть пустым.");

    static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    static void InRange(int value, int min, int max, string name)
    {
        if (value < min || value > max)
            throw new LauncherException(max == int.MaxValue
                ? $"{name} должен быть не меньше {min}."
                : $"{name} должен быть от {min} до {max}.");
    }

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9._/-]*$")]
    private static partial Regex RemoteName();
}
