using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    public AppSettings App { get; set; } = new();

    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(null, allowIntegerValues: false) },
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
            settings.History is null || settings.Logs is null || settings.App is null)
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

    public OfflinePolicy Offline { get; set; } = OfflinePolicy.Ask;
    public NewerServerPolicy NewerServer { get; set; } = NewerServerPolicy.Replace;
}

/// <summary>Что делать перед игрой, если сервер недоступен.</summary>
public enum OfflinePolicy { Ask, Play, Cancel }

/// <summary>Что делать перед игрой, если на сервере более новые сейвы.</summary>
public enum NewerServerPolicy { Replace, Ask }

/// <summary>Полная очистка освобождает больше места, быстрая занимает меньше времени.</summary>
public enum CleanupMode { Full, Quick }

public enum AppTheme { System, Light, Dark }

public enum GameWindow { Tray, Minimize, Keep }

public enum AfterGame { Show, Tray, Exit }

public enum UpdateChannel { Stable, Preview, Off }

public sealed class AppSettings
{
    public AppTheme Theme { get; set; } = AppTheme.System;
    public UpdateChannel Updates { get; set; } = UpdateChannel.Stable;

    /// <summary>Скачивать найденное обновление сразу. Установка всегда ждёт выхода или перезапуска.</summary>
    public bool DownloadUpdates { get; set; } = true;

    /// <summary>Куда деть окно, пока идёт игра.</summary>
    public GameWindow DuringGame { get; set; } = GameWindow.Tray;
    public AfterGame AfterGame { get; set; } = AfterGame.Show;

    /// <summary>Крестик прячет окно в область уведомлений, а не завершает программу.</summary>
    public bool CloseToTray { get; set; }
    public bool Notifications { get; set; } = true;

    /// <summary>При запуске открывать список профилей, если их несколько.</summary>
    public bool AskProfile { get; set; }

    /// <summary>Предлагать перенос первого профиля из main в свою ветку.</summary>
    public bool OfferSeparate { get; set; } = true;

    /// <summary>Предлагать установку, если программа запущена из случайной папки.</summary>
    public bool OfferInstall { get; set; } = true;
}

public sealed class HistorySettings
{
    public bool Compact { get; set; } = true;
    public int MinSnapshots { get; set; } = 2;
    public int MaxSnapshots { get; set; } = 10;
    public CleanupMode Cleanup { get; set; } = CleanupMode.Full;

    /// <summary>Делать перед игрой архив сейвов на этом компьютере.</summary>
    public bool Copies { get; set; } = true;
    public int CopyCount { get; set; } = 10;
    public int CopyDays { get; set; } = 30;
}

public sealed class LogSettings
{
    public int Retention { get; set; } = 20;
}

/// <summary>Проверенные настройки с подставленными папками по умолчанию.</summary>
public sealed partial record LauncherConfig
{
    /// <summary>Номер первого профиля, пока он лежит в main. После переноса номер у него такой же, как у остальных.</summary>
    public const string MainProfile = "main";

    /// <summary>Ветки остальных профилей: profile/номер.</summary>
    public const string ProfilePrefix = "profile/";

    public required string GameExe { get; init; }
    public required string GameWorkingDirectory { get; init; }
    public required string GameArguments { get; init; }
    public required string SharedSaves { get; init; }
    public required string Repository { get; init; }
    public required string Backups { get; init; }
    public required string Logs { get; init; }
    public required string Remote { get; init; }

    /// <summary>Ветка выбранного профиля.</summary>
    public required string Branch { get; init; }

    /// <summary>Ветка с описанием. В репозиториях прежних версий в ней лежит первый профиль.</summary>
    public required string MainBranch { get; init; }
    public required string? UserName { get; init; }
    public required string? UserEmail { get; init; }
    public required string CommitMessage { get; init; }
    public required string ComputerName { get; init; }
    public required TimeSpan NetworkTimeout { get; init; }
    public required OfflinePolicy Offline { get; init; }
    public required NewerServerPolicy NewerServer { get; init; }
    public required CleanupMode Cleanup { get; init; }
    public required bool Compact { get; init; }
    public required int MinSnapshots { get; init; }
    public required int MaxSnapshots { get; init; }
    public required bool Copies { get; init; }
    public required int CopyCount { get; init; }
    public required int CopyDays { get; init; }
    public required int LogRetention { get; init; }

    public string GameProcessName =>
        GameExe.Length == 0 ? "SnowRunner" : Path.GetFileNameWithoutExtension(GameExe);

    public string ProfileId => Branch == MainBranch ? MainProfile : Branch[ProfilePrefix.Length..];

    /// <summary>Копии выбранного профиля. Пока первый лежит в main, его копии лежат прямо в папке копий, как и раньше.</summary>
    public string ProfileBackups => Branch == MainBranch ? Backups : Path.Combine(Backups, Branch.Replace('/', '-'));

    public LauncherConfig ForProfile(string id) => this with { Branch = id == MainProfile ? MainBranch : ProfilePrefix + id };

    /// <summary>Те же настройки для другой папки репозитория. Профиль берётся тот, который выбран в ней.</summary>
    public LauncherConfig ForRepository(string folder) => this with { Repository = folder, Branch = SelectedBranch(folder, MainBranch) };

    /// <summary>
    /// Выбранный профиль хранит сам репозиторий: его рабочие файлы и есть сейвы этого профиля.
    /// Отдельная настройка могла бы с ними разойтись.
    /// </summary>
    static string SelectedBranch(string repository, string main)
    {
        const string prefix = "ref: refs/heads/";
        // Незаконченная смена профиля важнее: файлы уже могли смениться.
        foreach (var name in new[] { SaveRepository.SwitchFile, "HEAD" })
        {
            try
            {
                var text = File.ReadAllText(Path.Combine(repository, ".git", name)).Trim();
                if (text.StartsWith(prefix, StringComparison.Ordinal) && (text[prefix.Length..] == main || IsProfileBranch(text[prefix.Length..]))) return text[prefix.Length..];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Репозитория ещё нет. */ }
        }
        return main;
    }

    public static bool IsProfileBranch(string branch) => ProfileBranch().IsMatch(branch);

    public static LauncherConfig Resolve(Settings settings, AppPaths paths)
    {
        var history = settings.History;
        InRange(history.MinSnapshots, 1, int.MaxValue, "Наименьшее число снимков");
        InRange(history.MaxSnapshots, 1, int.MaxValue, "Наибольшее число снимков");
        if (history.MaxSnapshots <= history.MinSnapshots)
            throw new LauncherException("Наибольшее число снимков должно быть больше наименьшего.");
        InRange(history.CopyCount, 1, 1000, "Число хранимых копий");
        InRange(history.CopyDays, 1, 3650, "Срок хранения копий в днях");
        InRange(settings.Logs.Retention, 1, 1000, "Число хранимых логов");
        InRange(settings.Git.NetworkTimeoutSeconds, 10, 600, "Время ожидания сервера в секундах");

        var remote = NotEmpty(settings.Git.Remote, "имя сервера в Git");
        if (!RemoteName().IsMatch(remote))
            throw new LauncherException($"Недопустимое имя сервера в Git: '{remote}'.");

        var branch = NotEmpty(settings.Git.Branch, "ветка");
        var repository = Folder(settings.Folders.Repository, paths.DefaultRepository, "личного репозитория");
        var exe = Folder(settings.Folders.GameExe, "", "файла игры");
        return new LauncherConfig
        {
            GameExe = exe,
            GameWorkingDirectory = Folder(settings.Folders.GameWorkingDirectory,
                exe.Length == 0 ? "" : Path.GetDirectoryName(exe) ?? "", "рабочей папки игры"),
            GameArguments = settings.Game.Arguments?.Trim() ?? "",
            SharedSaves = Folder(settings.Folders.SharedSaves, paths.DefaultSharedSaves, "папки сейвов игры"),
            Repository = repository,
            Backups = Folder(settings.Folders.Backups, paths.DefaultBackups, "локальных копий"),
            Logs = Folder(settings.Folders.Logs, paths.DefaultLogs, "логов"),
            Remote = remote,
            Branch = SelectedBranch(repository, branch),
            MainBranch = branch,
            UserName = Trimmed(settings.Git.UserName),
            UserEmail = Trimmed(settings.Git.UserEmail),
            CommitMessage = NotEmpty(settings.Git.CommitMessage, "подпись снимков"),
            ComputerName = Trimmed(settings.Git.ComputerName) ?? Environment.MachineName,
            NetworkTimeout = TimeSpan.FromSeconds(settings.Git.NetworkTimeoutSeconds),
            Offline = settings.Git.Offline,
            NewerServer = settings.Git.NewerServer,
            Cleanup = history.Cleanup,
            Compact = history.Compact,
            MinSnapshots = history.MinSnapshots,
            MaxSnapshots = history.MaxSnapshots,
            Copies = history.Copies,
            CopyCount = history.CopyCount,
            CopyDays = history.CopyDays,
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
        ?? throw new LauncherException($"Не заполнено: {name}.");

    static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    static void InRange(int value, int min, int max, string name)
    {
        if (value < min || value > max)
            throw new LauncherException(max == int.MaxValue
                ? $"{name}: укажи не меньше {min}."
                : $"{name}: укажи от {min} до {max}.");
    }

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9._/-]*$")]
    private static partial Regex RemoteName();

    [GeneratedRegex("^" + ProfilePrefix + "[0-9a-f]{8}$")]
    private static partial Regex ProfileBranch();
}
