namespace SnowDepot;

/// <summary>
/// Расположение данных приложения и папок по умолчанию.
/// Переменные среды читаются напрямую: так тесты работают в изолированном профиле.
/// </summary>
public sealed class AppPaths
{
    public AppPaths(string localAppData, string publicRoot)
    {
        DataRoot = Path.Combine(localAppData, "SnowDepot");
        DefaultSharedSaves = Path.Combine(publicRoot, "Documents", "Steam", "RUNE", "1465360", "remote");
        LocalAppData = localAppData;
        PublicRoot = publicRoot;
    }

    public string LocalAppData { get; }
    public string PublicRoot { get; }
    public string DataRoot { get; }

    public string SettingsFile => Path.Combine(DataRoot, "settings.json");

    /// <summary>Личная запись о текущей сессии: по ней папки находятся, даже если настройки потеряны.</summary>
    public string SessionRecordFile => Path.Combine(DataRoot, "session.json");

    public string LockFile => Path.Combine(DataRoot, "session.lock");

    /// <summary>Список снимков сервера без самих сейвов. Служебная папка, создаётся заново при необходимости.</summary>
    public string ServerCatalog => Path.Combine(DataRoot, "ServerCatalog");

    /// <summary>Имена профилей, прочитанные с сервера при последней проверке.</summary>
    public string ProfilesFile => Path.Combine(DataRoot, "profiles.json");

    /// <summary>Git, который скачала сама программа.</summary>
    public string PortableGit => Path.Combine(DataRoot, "Git");

    public string DefaultSharedSaves { get; }
    public string DefaultRepository => Path.Combine(DataRoot, "SavesRepo");
    public string DefaultBackups => Path.Combine(DataRoot, "Backups");
    public string DefaultLogs => Path.Combine(DataRoot, "Logs");

    public static AppPaths FromEnvironment() => new(Required("LOCALAPPDATA"), Required("PUBLIC"));

    static string Required(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            throw new LauncherException($"Не задана переменная среды {name}.");
        return Path.GetFullPath(value);
    }
}
