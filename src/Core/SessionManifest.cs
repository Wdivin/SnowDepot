using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SnowDepot;

/// <summary>Стадии сессии в порядке прохождения. Имена записываются в манифест.</summary>
public enum SessionStage
{
    Prepared,
    OriginalMoveStarted,
    OriginalMoved,
    UserCopyStarted,
    UserCopyCompleted,
    GameStartRequested,
    GameRunning,
    PlayedMoveStarted,
    PlayedMoved,
    OriginalRestoreStarted,
    OriginalRestored,
    RepositorySyncStarted,
    RepositorySynced,
    Completed,
}

/// <summary>
/// Манифест рядом с сохранениями игры. Формат общий со скриптом Snowrunner-Starter:
/// схемы 1 и 2 понимают обе программы. Схема 3 пишется при нестандартной папке сейвов,
/// чтобы скрипт не пытался восстановить её по своим фиксированным путям.
/// </summary>
sealed partial class SessionManifest
{
    public const string FileName = "SRunner_Session.json";
    public const int ScriptSchema = 2;
    public const int CustomFolderSchema = 3;

    public int SchemaVersion { get; set; } = 1;
    [JsonRequired] public string SessionId { get; set; } = "";
    [JsonRequired] public string User { get; set; } = "";
    [JsonRequired] public string Stage { get; set; } = "";
    [JsonRequired] public bool OriginalExisted { get; set; }
    public string? GameProcessName { get; set; }
    public int? GameProcessId { get; set; }
    public bool Offline { get; set; }
    public bool PlayedSuperseded { get; set; }
    public string? Started { get; set; }
    public string? Updated { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Other { get; set; }

    [JsonIgnore]
    public SessionStage CurrentStage
    {
        get => ParseStage(Stage) ?? throw new LauncherException($"Неизвестная стадия '{Stage}'.");
        set => Stage = value.ToString();
    }

    public static string CurrentUser =>
        $@"{Environment.GetEnvironmentVariable("USERDOMAIN")}\{Environment.GetEnvironmentVariable("USERNAME")}";

    public static SessionManifest Read(string path)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<SessionManifest>(File.ReadAllText(path), Settings.Json)
                ?? throw new LauncherException("Манифест пуст.");
            manifest.Validate();
            return manifest;
        }
        catch (Exception ex) when (ex is JsonException or LauncherException or IOException or UnauthorizedAccessException)
        {
            throw new LauncherException(
                $"Манифест сессии повреждён или несовместим: {path}. {ex.Message} Не удаляй временные папки.", ex);
        }
    }

    void Validate()
    {
        if (SchemaVersion is < 1 or > CustomFolderSchema) throw new LauncherException($"Неподдерживаемая SchemaVersion '{SchemaVersion}'.");
        if (SessionId is null || !Id().IsMatch(SessionId)) throw new LauncherException("Некорректный SessionId.");
        if (string.IsNullOrWhiteSpace(User)) throw new LauncherException("Поле User пусто.");
        if (ParseStage(Stage) is null) throw new LauncherException($"Неизвестная стадия '{Stage}'.");
    }

    static SessionStage? ParseStage(string? stage) => stage switch
    {
        // Названия из первой версии скрипта.
        "Preparing" => SessionStage.Prepared,
        "OriginalSaved" => SessionStage.OriginalMoved,
        "UserSavesLoaded" => SessionStage.UserCopyCompleted,
        "PlayedSavesCaptured" => SessionStage.PlayedMoved,
        not null when Enum.TryParse<SessionStage>(stage, out var value) && value.ToString() == stage => value,
        _ => null,
    };

    [GeneratedRegex("^[0-9a-fA-F]{32}$")]
    private static partial Regex Id();
}

/// <summary>Личная запись: где идёт сессия и в какой репозиторий вернуть сохранения.</summary>
sealed class SessionRecord
{
    [JsonRequired] public string SessionId { get; set; } = "";
    [JsonRequired] public string SharedSaves { get; set; } = "";
    [JsonRequired] public string Repository { get; set; } = "";

    /// <summary>Ветка профиля, в котором играли. Пусто — первый профиль: до версии 1.2 других не было.</summary>
    public string? Branch { get; set; }
}
